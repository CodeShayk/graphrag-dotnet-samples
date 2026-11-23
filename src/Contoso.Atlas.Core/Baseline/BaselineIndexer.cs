using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

namespace Contoso.Atlas.Core.Baseline;

/// <summary>Embeds baseline chunks in batches of 32 and upserts them into the "chunks" collection.</summary>
public sealed class BaselineIndexer(VectorStore store, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    private const int Dimensions = 768;   // must match [VectorStoreVector(768)] on ChunkRecord

    public async Task IndexAsync(IReadOnlyList<BaselineChunk> chunks, CancellationToken ct)
    {
        VectorStoreCollection<string, ChunkRecord> collection = store.GetCollection<string, ChunkRecord>("chunks");
        await collection.EnsureCollectionExistsAsync(ct);

        foreach (BaselineChunk[] batch in chunks.Chunk(32))
        {
            GeneratedEmbeddings<Embedding<float>> vectors = await embedder.GenerateAsync(
                batch.Select(c => "search_document: " + c.Text), cancellationToken: ct);

            if (vectors.Count != batch.Length)
                throw new InvalidOperationException($"Sent {batch.Length} inputs, received {vectors.Count} embeddings.");
            if (vectors.FirstOrDefault(v => v.Vector.Length != Dimensions) is { } wrong)
                throw new InvalidOperationException($"Embedding has {wrong.Vector.Length} dimensions; ChunkRecord expects {Dimensions}.");

            var records = batch.Zip(vectors, (c, v) => new ChunkRecord
            {
                Id = c.Id, DocumentId = c.DocumentId, Ordinal = c.Ordinal,
                Text = c.Text, TokenCount = c.TokenCount, Embedding = v.Vector
            });
            await collection.UpsertAsync(records, ct);
        }
    }
}
