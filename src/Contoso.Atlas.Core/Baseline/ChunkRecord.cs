using Microsoft.Extensions.VectorData;

namespace Contoso.Atlas.Core.Baseline;

public sealed class ChunkRecord
{
    [VectorStoreKey] public string Id { get; set; } = "";
    [VectorStoreData] public string DocumentId { get; set; } = "";
    [VectorStoreData] public int Ordinal { get; set; }
    [VectorStoreData] public string Text { get; set; } = "";
    [VectorStoreData] public int TokenCount { get; set; }

    [VectorStoreVector(768, DistanceFunction = DistanceFunction.CosineSimilarity)]
    public ReadOnlyMemory<float> Embedding { get; set; }
}
