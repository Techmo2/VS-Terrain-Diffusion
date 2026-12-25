using System;
using System.Collections.Generic;
using System.IO;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Native;

/// <summary>
/// The world setting MIGraphX model fusion (<see cref="InferenceSettings.MigraphxFusion"/>): whether MIGraphX may
/// fuse reductions and pointwise operations when it compiles a model for the GPU.
///
/// <para>On some systems MIGraphX cannot compile a model with these fusions on: the river-aware base fails in
/// <c>rewrite_reshapes</c>, <c>fuse_reduce</c> and <c>fuse_pointwise_reduce</c> with
/// <c>same_dims: pointwise: Dimensions do not match</c> (seen with ROCm 7.2 and onnxruntime-migraphx 1.24.4), and the
/// model never loads. Turning the setting off compiles every model without them, more slowly.</para>
///
/// <para>MIGraphX reads its switches from the process environment, so turning the setting off starts the inference
/// worker with <see cref="FusionsOff"/> (<see cref="RuntimePlan.ProcessEnvironment"/>). A variable already set in the
/// game's environment is left as it is. MIGraphX names a cached program after the model and its input shapes alone,
/// so programs compiled without fusion are kept apart (<see cref="CacheDirectory"/>): changing the setting compiles
/// afresh rather than reusing programs compiled the other way.</para>
/// </summary>
internal static class MigraphxFusion
{
    /// <summary>MIGraphX's switches for the two fusions.</summary>
    private static readonly KeyValuePair<string, string>[] FusionsOff =
    {
        new("MIGRAPHX_DISABLE_REDUCE_FUSION", "1"),
        new("MIGRAPHX_DISABLE_POINTWISE_FUSION", "1")
    };

    /// <summary>The subdirectory of the MIGraphX cache that holds programs compiled without fusion.</summary>
    private const string FusionOffDirectory = "fusion-off";

    /// <summary>The variables an inference worker starts with.</summary>
    /// <param name="provider">The world's inference provider.</param>
    /// <param name="fusion">The world's setting.</param>
    /// <returns>Name and value pairs: <see cref="FusionsOff"/> on MIGraphX with the setting off, otherwise none.</returns>
    public static IReadOnlyList<KeyValuePair<string, string>> WorkerEnvironment(InferenceProvider provider, bool fusion) =>
        provider == InferenceProvider.Migraphx && !fusion ? FusionsOff : Array.Empty<KeyValuePair<string, string>>();

    /// <summary>Where MIGraphX caches the programs it compiles under the setting.</summary>
    /// <param name="cache">The MIGraphX cache (<see cref="OnnxRuntimeBootstrap.MigraphxCacheDirectory"/>).</param>
    /// <param name="fusion">The world's setting.</param>
    /// <returns><paramref name="cache"/> with fusion on, a subdirectory of it with fusion off.</returns>
    public static string CacheDirectory(string cache, bool fusion) =>
        fusion ? cache : Path.Combine(cache, FusionOffDirectory);

    /// <summary>
    /// What to add to the message of a worker that failed for good: on MIGraphX with fusion on, where to turn it off.
    /// </summary>
    /// <param name="provider">The world's inference provider.</param>
    /// <param name="fusion">The world's setting.</param>
    /// <returns>A sentence starting with a space, or an empty string.</returns>
    public static string FailureHint(InferenceProvider provider, bool fusion) =>
        provider == InferenceProvider.Migraphx && fusion
            ? $" If MIGraphX could not compile a model, turn off MIGraphX model fusion " +
              $"({InferenceSettings.Code(nameof(InferenceSettings.MigraphxFusion))}) in the world's settings or with " +
              "/worldconfig, then restart."
            : "";
}
