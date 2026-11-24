using System.Numerics.Tensors;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Embeddings;

public sealed class EmbeddingBatcher(
    IEmbeddingGenerator<string, Embedding<float>> generator,
    IOptions<EmbeddingOptions> options,
    ILogger<EmbeddingBatcher> logger)
{
    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        int dims = options.Value.Space.Dimensions;        // 768
        var vectors = new List<float[]>(inputs.Count);
        int renormalized = 0;

        foreach (var batch in inputs.Chunk(options.Value.BatchSize))   // 32
        {
            var embeddings = await generator.GenerateAsync(batch, cancellationToken: ct);
            if (embeddings.Count != batch.Length)
                throw new InvalidOperationException($"Sent {batch.Length} inputs, got {embeddings.Count} vectors.");

            foreach (var embedding in embeddings)
            {
                float[] v = embedding.Vector.ToArray();
                if (v.Length != dims)
                    throw new InvalidOperationException($"Expected {dims} dimensions, got {v.Length}.");

                float norm = TensorPrimitives.Norm(v);
                if (norm == 0f) throw new InvalidOperationException("Embedding has zero norm.");
                if (MathF.Abs(norm - 1f) > 1e-3f) renormalized++;
                TensorPrimitives.Divide(v, norm, v);
                vectors.Add(v);
            }
        }

        logger.LogInformation("Embedded {Count} inputs; {Renormalized} were not unit length.", vectors.Count, renormalized);
        return vectors;
    }
}
