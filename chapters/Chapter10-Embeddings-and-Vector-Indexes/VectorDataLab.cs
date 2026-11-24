using CommunityToolkit.VectorData.PgVector;
using Microsoft.Extensions.VectorData;
using Npgsql;

namespace Contoso.Atlas.Labs.Chapter10;

// Listing 10.8: the VectorData seam for a vector-only collection. Atlas's graph-adjacent vectors go through
// IVectorIndex instead (Section 10.5), so no lab command calls this; it shows the connector's shape and compiles
// against the pinned packages.
public sealed class TextUnitVectorRecord
{
    [VectorStoreKey] public string Id { get; set; } = "";
    [VectorStoreData(IsIndexed = true)] public string AclGroup { get; set; } = "";
    [VectorStoreData] public string DocumentId { get; set; } = "";
    [VectorStoreData] public string EmbeddingSpace { get; set; } = "";

    [VectorStoreVector(768, DistanceFunction = DistanceFunction.CosineSimilarity, IndexKind = IndexKind.Hnsw)]
    public ReadOnlyMemory<float> Embedding { get; set; }
}

public static class VectorDataLab
{
    public static async Task SearchAsync(
        NpgsqlDataSource dataSource, ReadOnlyMemory<float> queryVector, CancellationToken ct)
    {
        VectorStore store = new PostgresVectorStore(dataSource, ownsDataSource: false);   // the pool stays Atlas's singleton
        VectorStoreCollection<string, TextUnitVectorRecord> units =
            store.GetCollection<string, TextUnitVectorRecord>("text_unit_vectors");
        await units.EnsureCollectionExistsAsync(ct);

        await foreach (var hit in units.SearchAsync(queryVector, top: 10, cancellationToken: ct))
            Console.WriteLine($"{hit.Record.Id} {hit.Score:F3}");
    }
}
