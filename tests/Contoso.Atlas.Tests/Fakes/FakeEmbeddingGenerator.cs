using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Tests.Fakes;

/// <summary>
/// A deterministic, offline embedding generator: each lowercase word is hashed into one of
/// <see cref="Dimensions"/> buckets and the vector is L2-normalized, so texts that share words are close.
/// It records every input it receives and every batch call.
/// </summary>
public sealed class FakeEmbeddingGenerator(int dimensions = 768) : IEmbeddingGenerator<string, Embedding<float>>
{
    public int Dimensions { get; } = dimensions;

    public List<string> Inputs { get; } = [];

    public List<int> BatchSizes { get; } = [];

    /// <summary>When set, the generator returns this many fewer embeddings than inputs (to test the count guard).</summary>
    public int DropFromEachBatch { get; set; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var batch = values.ToList();
        Inputs.AddRange(batch);
        BatchSizes.Add(batch.Count);
        var embeddings = batch.Take(Math.Max(0, batch.Count - DropFromEachBatch)).Select(v => new Embedding<float>(Vector(v)));
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(embeddings));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    public float[] Vector(string text)
    {
        var vector = new float[Dimensions];
        foreach (var word in text.ToLowerInvariant().Split([' ', '\n', '\t', ',', '.', ':', '?', '(', ')', '[', ']', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (word is "search_document" or "search_query") continue;
            var bucket = BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(word)), 0) % (uint)Dimensions;
            vector[bucket] += 1f;
        }
        var norm = MathF.Sqrt(vector.Sum(x => x * x));
        if (norm > 0)
        {
            for (var i = 0; i < vector.Length; i++) vector[i] /= norm;
        }
        else
        {
            vector[0] = 1f;
        }
        return vector;
    }
}
