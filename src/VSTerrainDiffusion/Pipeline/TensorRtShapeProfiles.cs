namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// The input shapes TensorRT RTX builds engines for. It refuses to build for a symbolic dimension
/// it has no profile for ("kOPT values for profile 0 violate shape constraints"), and the pipeline
/// calls each graph at one spatial size, so the profiles come from its tile constants. Only the
/// base model varies, in batch.
/// </summary>
internal static class TensorRtShapeProfiles
{
    /// <summary>Min and max profile in the EP's <c>name:dimxdim</c> notation, or null if none.</summary>
    internal static (string Min, string Max)? For(string modelName)
    {
        const int coarse = WorldPipeline.CoarseTileSize;
        const int latent = WorldPipeline.LatentTileSize;
        const int decoder = WorldPipeline.DecoderTileSize;

        switch (modelName)
        {
            case "coarse":
            {
                // The model's noisy channels plus five conditioning channels, and five scalar inputs.
                int channels = Core.InferenceSettings.Current.CoarseModel.Channels + 5;
                string shape = $"x:1x{channels}x{coarse}x{coarse},noise_labels:1," +
                               "cond_0:1,cond_1:1,cond_2:1,cond_3:1,cond_4:1";
                return (shape, shape);
            }

            case "base":
            {
                int maxBatch = WorldPipeline.ResolveLatentBatchSize();
                string min = $"x:1x5x{latent}x{latent},noise_labels:1,cond_0:1x58";
                string max = $"x:{maxBatch}x5x{latent}x{latent},noise_labels:{maxBatch},cond_0:{maxBatch}x58";
                return (min, max);
            }

            case "controlled":
            {
                // The base's inputs plus the river control image (native resolution, eight times the
                // latent tile) and its strength.
                int maxBatch = WorldPipeline.ResolveLatentBatchSize();
                const int control = latent * 8;
                string min = $"x:1x5x{latent}x{latent},noise_labels:1,cond_0:1x58," +
                             $"control:1x6x{control}x{control},control_scale:1";
                string max = $"x:{maxBatch}x5x{latent}x{latent},noise_labels:{maxBatch},cond_0:{maxBatch}x58," +
                             $"control:{maxBatch}x6x{control}x{control},control_scale:{maxBatch}";
                return (min, max);
            }

            case "decoder":
            {
                // Not batched: one window saturates the GPU.
                string shape = $"x:1x5x{decoder}x{decoder},noise_labels:1";
                return (shape, shape);
            }

            default:
                return null;
        }
    }
}
