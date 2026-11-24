namespace Contoso.Atlas.Core.Embeddings;

/// <summary>What a vector belongs to. Each backend maps a target to a whitelisted label, index or table.</summary>
public enum VectorTarget
{
    Entities,
    TextUnits,
    CommunityReports,   // Chapter 12

    /// <summary>
    /// Chapter 20: the second embedding of a mixed entity's scoped description, in its own vector index, because one
    /// vector can't stand for two texts. It lives on the same Entity node or row, under scoped property names.
    /// </summary>
    ScopedEntities,
}

/// <summary>One vector to store on an existing node or row, with the space and input hash that produced it.</summary>
public sealed record VectorRecord(string Id, float[] Vector, string Space, string InputHash);

/// <summary>A search hit. <see cref="Similarity"/> is cosine similarity, higher is closer, on both backends.</summary>
public sealed record VectorHit(string Id, string? Name, string? Type, double Similarity);

/// <summary>A stored vector, read back for the exact (brute-force) reference.</summary>
public sealed record StoredVector(string Id, float[] Vector);

/// <summary>
/// Graph-adjacent vectors: they live on the nodes or rows they describe, in the store selected by
/// Atlas:Storage:Provider. Both implementations return cosine similarity.
/// </summary>
public interface IVectorIndex
{
    /// <summary>Creates the vector indexes (and, on PostgreSQL, the extension and columns) that are missing.</summary>
    Task EnsureIndexesAsync(CancellationToken ct);

    /// <summary>Writes vectors onto existing nodes or rows; a vector for a missing id fails the batch.</summary>
    Task UpsertAsync(VectorTarget target, IReadOnlyList<VectorRecord> records, CancellationToken ct);

    /// <summary>The k nearest stored vectors in <paramref name="space"/>, most similar first.</summary>
    Task<IReadOnlyList<VectorHit>> SearchAsync(VectorTarget target, float[] query, int k, EmbeddingSpace space, CancellationToken ct);

    /// <summary>
    /// Chapter 14: the k nearest stored vectors in the current embedding space (Atlas:Embedding), most similar first, as
    /// a stream. Callers run EmbeddingSpaceGuard first, so the space filter never hides a foreign vector silently.
    /// </summary>
    IAsyncEnumerable<VectorHit> SearchAsync(VectorTarget target, ReadOnlyMemory<float> query, int k, CancellationToken ct);

    /// <summary>The distinct non-null embedding spaces stored for the target.</summary>
    Task<IReadOnlyList<string>> GetSpacesAsync(VectorTarget target, CancellationToken ct);

    /// <summary>Id to stored input hash, for rows whose vector is in <paramref name="space"/>.</summary>
    Task<IReadOnlyDictionary<string, string>> GetInputHashesAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct);

    /// <summary>Every stored vector in <paramref name="space"/>.</summary>
    Task<IReadOnlyList<StoredVector>> ReadVectorsAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct);
}

/// <summary>The whitelisted names each target maps to (Section 9.8's rule for anything structural).</summary>
public static class VectorTargets
{
    public static string Neo4jLabel(VectorTarget target) => target switch
    {
        VectorTarget.Entities or VectorTarget.ScopedEntities => "Entity",
        VectorTarget.TextUnits => "TextUnit",
        VectorTarget.CommunityReports => "CommunityReport",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Not a vector target."),
    };

    public static string Neo4jIndex(VectorTarget target) => target switch
    {
        VectorTarget.Entities => "entity_embedding",
        VectorTarget.ScopedEntities => "entity_scoped_embedding",
        VectorTarget.TextUnits => "text_unit_embedding",
        VectorTarget.CommunityReports => "community_report_embedding",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Not a vector target."),
    };

    public static string Table(VectorTarget target) => target switch
    {
        VectorTarget.Entities or VectorTarget.ScopedEntities => "entities",
        VectorTarget.TextUnits => "text_units",
        VectorTarget.CommunityReports => "community_reports",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Not a vector target."),
    };

    /// <summary>The key column of the target's table: community_reports is keyed by community_id.</summary>
    public static string KeyColumn(VectorTarget target) => target == VectorTarget.CommunityReports ? "community_id" : "id";

    /// <summary>Chapter 20: the Neo4j property for a target's vector, space or input hash ("embedding" → "scopedEmbedding").</summary>
    public static string Neo4jProperty(VectorTarget target, string name) =>
        target == VectorTarget.ScopedEntities ? "scoped" + char.ToUpperInvariant(name[0]) + name[1..] : name;

    /// <summary>Chapter 20: the PostgreSQL column for a target's vector, space or input hash ("embedding" → "scoped_embedding").</summary>
    public static string Column(VectorTarget target, string name) =>
        target == VectorTarget.ScopedEntities ? "scoped_" + name : name;
}

/// <summary>Converts each backend's score to cosine similarity.</summary>
public static class VectorScores
{
    /// <summary>Neo4j's cosine index reports (1 + cos) / 2 on a [0, 1] scale.</summary>
    public static double FromNeo4jCosine(double score) => 2 * score - 1;

    /// <summary>pgvector's &lt;=&gt; is cosine distance, 1 − cos.</summary>
    public static double FromPgVectorDistance(double distance) => 1 - distance;
}
