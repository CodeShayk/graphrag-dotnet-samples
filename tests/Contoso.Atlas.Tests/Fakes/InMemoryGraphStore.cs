using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Tests.Fakes;

/// <summary>
/// The read side of <see cref="IGraphStore"/> in memory, for the search chapters' tests: entities, relationships, text
/// units, mentions, communities and reports. The capped hop follows Listing 14.2's semantics: per frontier entity,
/// a service's pinned kinds first, then by weight descending and neighbour id, sliced to the fetch cap.
/// </summary>
public sealed class InMemoryGraphStore : IGraphStore
{
    public List<GraphEntity> Entities { get; } = [];
    public List<GraphRelationship> Relationships { get; } = [];
    public List<TextUnit> Units { get; } = [];
    public List<MentionEdge> Mentions { get; } = [];
    public List<GraphCommunity> Communities { get; } = [];
    public List<CommunityReport> Reports { get; } = [];
    public List<(IReadOnlyList<string> Frontier, bool PinnedOnly)> Hops { get; } = [];

    public Task<IReadOnlyList<FetchedEdge>> GetNeighbourhoodAsync(IReadOnlyList<string> frontier, IReadOnlyList<string> pinnedKinds,
        int fetchPerEntity, bool pinnedOnly, CancellationToken cancellationToken)
    {
        lock (Hops) Hops.Add((frontier, pinnedOnly));
        var result = new List<FetchedEdge>();
        foreach (var from in frontier)
        {
            var touching = Relationships.Where(r => r.SourceId == from || r.TargetId == from)
                .Where(r => !pinnedOnly || pinnedKinds.Contains(r.Kind))
                .Select(r => (r, other: r.SourceId == from ? r.TargetId : r.SourceId))
                .OrderBy(x => from.StartsWith("service:", StringComparison.Ordinal) && pinnedKinds.Contains(x.r.Kind) ? 0 : 1)
                .ThenByDescending(x => x.r.Weight).ThenBy(x => x.other, StringComparer.Ordinal)
                .Take(fetchPerEntity);
            result.AddRange(touching.Select(x => new FetchedEdge(from, x.other, x.r)));
        }
        return Task.FromResult<IReadOnlyList<FetchedEdge>>(result);
    }

    public Task<Neighbourhood> GetNeighbourhoodAsync(NeighbourhoodQuery query, CancellationToken cancellationToken) =>
        Contoso.Atlas.Core.Storage.NeighbourhoodExpander.ExpandAsync(query,
            (ids, _) => Task.FromResult<IReadOnlyList<GraphEntity>>([.. Entities.Where(e => ids.Contains(e.Id))]),
            (ids, _) => Task.FromResult<IReadOnlyList<GraphRelationship>>([.. Relationships.Where(r => ids.Contains(r.SourceId) || ids.Contains(r.TargetId))]),
            cancellationToken);

    public Task<IReadOnlyList<TextUnit>> GetTextUnitsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TextUnit>>([.. Units.Where(u => ids.Contains(u.Id))]);

    public Task<IReadOnlyList<MentionEdge>> GetMentionsAsync(IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MentionEdge>>([.. Mentions.Where(m => entityIds.Contains(m.EntityId))]);

    public Task<CommunityReportSet> GetCommunityReportsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new CommunityReportSet([.. Communities], [.. Reports.Where(r => Communities.Any(c => c.Id == r.CommunityId))]));

    public Task<IReadOnlyList<ProvenanceRecord>> GetProvenanceAsync(string entityId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProvenanceRecord>>([.. Mentions.Where(m => m.EntityId == entityId)
            .Select(m => Units.First(u => u.Id == m.TextUnitId))
            .GroupBy(u => u.DocumentId)
            .Select(g => new ProvenanceRecord(g.Key, g.Key, g.First().AclGroup, [.. g.Select(u => u.Id)]))]);

    /// <summary>
    /// Chapter 17's keyword leg in memory: a unit scores one point per question term it contains as a whole word and
    /// ten per identifier, so identifiers dominate as IDF makes them do in BM25; the scope filter runs before the limit.
    /// </summary>
    public List<string> KeywordQueries { get; } = [];

    public Task<IReadOnlyList<KeywordHit>> SearchTextUnitsAsync(string question, IReadOnlyCollection<string> scopes, int limit,
        CancellationToken cancellationToken)
    {
        lock (KeywordQueries) KeywordQueries.Add(question);
        var ids = Contoso.Atlas.Core.Search.Hybrid.KeywordQuery.Identifiers(question);
        var terms = Contoso.Atlas.Core.Search.Hybrid.KeywordQuery.Terms(question);
        return Task.FromResult<IReadOnlyList<KeywordHit>>([.. Units
            .Where(u => scopes.Contains(u.AclGroup))
            .Select(u => new KeywordHit(u.Id,
                ids.Count(i => Contoso.Atlas.Core.Search.Quality.Anchors.ContainsWord(u.Text, i)) * 10.0
                + terms.Count(t => Contoso.Atlas.Core.Search.Quality.Anchors.ContainsWord(u.Text, t))))
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score).ThenBy(h => h.TextUnitId, StringComparer.Ordinal)
            .Take(limit)]);
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task UpsertDocumentsAsync(IReadOnlyList<Document> documents, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task UpsertTextUnitsAsync(IReadOnlyList<TextUnit> units, CancellationToken cancellationToken) { Units.AddRange(units); return Task.CompletedTask; }
    public Task UpsertEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken cancellationToken) { Entities.AddRange(entities); return Task.CompletedTask; }
    public Task UpsertRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken cancellationToken) { Relationships.AddRange(relationships); return Task.CompletedTask; }
    public Task UpsertMentionsAsync(IReadOnlyList<MentionEdge> mentions, CancellationToken cancellationToken) { Mentions.AddRange(mentions); return Task.CompletedTask; }
    public Task<DeletionResult> DeleteDocumentAsync(string documentId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task ReplaceCommunitiesAsync(IReadOnlyList<GraphCommunity> communities, CancellationToken cancellationToken) { Communities.Clear(); Communities.AddRange(communities); return Task.CompletedTask; }
    public Task UpsertCommunityReportsAsync(IReadOnlyList<CommunityReport> reports, CancellationToken cancellationToken) { Reports.AddRange(reports); return Task.CompletedTask; }
    public Task RemoveOrphansAsync(DeletionResult candidates, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task SweepOrphansAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// An exact (brute-force) vector index over vectors the test supplies, in one space unless <see cref="Spaces"/> says
/// otherwise. Similarity is cosine, higher is closer, as on both real backends.
/// </summary>
public sealed class InMemoryVectorIndex : IVectorIndex
{
    public Dictionary<VectorTarget, Dictionary<string, float[]>> Vectors { get; } = new()
    {
        [VectorTarget.Entities] = [], [VectorTarget.TextUnits] = [], [VectorTarget.CommunityReports] = [],
    };

    /// <summary>The spaces GetSpacesAsync reports; null means the current space only.</summary>
    public IReadOnlyList<string>? Spaces { get; set; }

    public EmbeddingSpace Space { get; set; } = new EmbeddingOptions().Space;

    public async IAsyncEnumerable<VectorHit> SearchAsync(VectorTarget target, ReadOnlyMemory<float> query, int k,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var hit in await SearchAsync(target, query.ToArray(), k, Space, ct))
            yield return hit;
    }

    public Task<IReadOnlyList<VectorHit>> SearchAsync(VectorTarget target, float[] query, int k, EmbeddingSpace space, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VectorHit>>([.. Vectors[target]
            .Select(p => new VectorHit(p.Key, null, null, TensorPrimitives.CosineSimilarity(query, p.Value)))
            .OrderByDescending(h => h.Similarity).ThenBy(h => h.Id, StringComparer.Ordinal).Take(k)]);

    public Task<IReadOnlyList<string>> GetSpacesAsync(VectorTarget target, CancellationToken ct) =>
        Task.FromResult(Spaces ?? (Vectors[target].Count == 0 ? [] : (IReadOnlyList<string>)[Space.ToString()]));

    public Task EnsureIndexesAsync(CancellationToken ct) => Task.CompletedTask;

    public Task UpsertAsync(VectorTarget target, IReadOnlyList<VectorRecord> records, CancellationToken ct)
    {
        foreach (var r in records) Vectors[target][r.Id] = r.Vector;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> GetInputHashesAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    public Task<IReadOnlyList<StoredVector>> ReadVectorsAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoredVector>>([.. Vectors[target].Select(p => new StoredVector(p.Key, p.Value))]);
}
