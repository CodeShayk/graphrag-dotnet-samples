using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Resolution;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Local;

public sealed record SeedEntity(string EntityId, double Similarity, string Via);
public sealed record SeedResult(IReadOnlyList<SeedEntity> Seeds, IReadOnlyDictionary<string, double> Similarity);

public sealed class SeedFinder(
    IEmbeddingGenerator<string, Embedding<float>> embedder, EmbeddingInputs inputs, IVectorIndex vectors,
    AliasTable aliases, EmbeddingSpace space, IOptions<AtlasOptions> options, ILogger<SeedFinder> logger)
{
    public async Task<SeedResult> FindAsync(string question, CancellationToken ct)
    {
        LocalSearchOptions o = options.Value.Search.Local;
        await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(vectors, VectorTarget.Entities, space, ct);
        ReadOnlyMemory<float> q = await embedder.GenerateVectorAsync(
            inputs.ForQuery(question), cancellationToken: ct);   // "search_query: " + cap (Chapter 10)

        var similarity = new Dictionary<string, double>(StringComparer.Ordinal);
        await foreach (VectorHit hit in vectors.SearchAsync(VectorTarget.Entities, q, o.SimilarityPool, ct))
            similarity[hit.Id] = hit.Similarity;

        // Alias candidates join whatever their score; scoped rows count, so "ROS" yields two entities.
        List<SeedEntity> seeds = aliases.CandidatesIn(question)
            .Select(c => new SeedEntity(c.EntityId, similarity.GetValueOrDefault(c.EntityId), $"alias:{c.Surface}"))
            .Concat(similarity.OrderByDescending(p => p.Value).Take(o.TopKEntities)
                .Select(p => new SeedEntity(p.Key, p.Value, "vector")))
            .DistinctBy(s => s.EntityId)
            .ToList();

        logger.LogInformation("local.seeds {Question} {Seeds}", question,
            string.Join("; ", seeds.Select(s => $"{s.EntityId} {s.Via} {s.Similarity:F3}")));
        return new SeedResult(seeds, similarity);
    }

    /// <summary>
    /// The same steps with a question vector the caller already has (LocalSearch embeds once and reuses the vector for
    /// the text-unit pool; DRIFT embeds each follow-up for its repeat check).
    /// </summary>
    public async Task<SeedResult> FindAsync(string question, ReadOnlyMemory<float> q, CancellationToken ct, bool scoped = false)
    {
        LocalSearchOptions o = options.Value.Search.Local;
        await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(vectors, VectorTarget.Entities, space, ct);
        var similarity = new Dictionary<string, double>(StringComparer.Ordinal);
        await foreach (VectorHit hit in vectors.SearchAsync(VectorTarget.Entities, q, o.SimilarityPool, ct))
            similarity[hit.Id] = hit.Similarity;
        // Chapter 20: an eng-all caller matches a mixed entity through its scoped embedding, never the full one.
        if (scoped && (await vectors.GetSpacesAsync(VectorTarget.ScopedEntities, ct)).Count > 0)
        {
            await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(vectors, VectorTarget.ScopedEntities, space, ct);
            await foreach (VectorHit hit in vectors.SearchAsync(VectorTarget.ScopedEntities, q, o.SimilarityPool, ct))
                similarity[hit.Id] = hit.Similarity;
        }
        List<SeedEntity> seeds = aliases.CandidatesIn(question)
            .Select(c => new SeedEntity(c.EntityId, similarity.GetValueOrDefault(c.EntityId), $"alias:{c.Surface}"))
            .Concat(similarity.OrderByDescending(p => p.Value).Take(o.TopKEntities)
                .Select(p => new SeedEntity(p.Key, p.Value, "vector")))
            .DistinctBy(s => s.EntityId)
            .ToList();
        logger.LogInformation("local.seeds {Question} {Seeds}", question,
            string.Join("; ", seeds.Select(s => $"{s.EntityId} {s.Via} {s.Similarity:F3}")));
        return new SeedResult(seeds, similarity);
    }

    /// <summary>The question as the seed finder embeds it: "search_query: " plus the question, under the input cap.</summary>
    public async Task<ReadOnlyMemory<float>> EmbedAsync(string question, CancellationToken ct) =>
        await embedder.GenerateVectorAsync(inputs.ForQuery(question), cancellationToken: ct);
}
