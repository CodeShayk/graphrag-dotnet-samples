using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Local;

public sealed class NeighbourhoodExpander(IGraphStore store, IOptions<AtlasOptions> options)
{
    private static readonly string[] PinnedKinds = ["OWNS", "LEADS"];

    public async Task<IReadOnlyList<RankedEdge>> ExpandAsync(SeedResult seeds, CancellationToken ct)
    {
        LocalSearchOptions o = options.Value.Search.Local;
        HashSet<string> seedIds = [.. seeds.Seeds.Select(s => s.EntityId)];
        HashSet<string> expanded = [];
        List<RankedEdge> kept = [];
        List<string> frontier = [.. seedIds];

        for (int hop = 0; hop < o.Hops && frontier.Count > 0; hop++)
        {
            var fetched = await store.GetNeighbourhoodAsync(frontier, PinnedKinds, o.FetchPerEntity, pinnedOnly: false, ct);
            expanded.UnionWith(frontier);
            var ranked = NeighbourhoodRanker.CapPerEntity(fetched, seeds.Similarity, seedIds, o.MaxRelationshipsPerEntity);
            kept.AddRange(ranked);
            frontier = [.. Endpoints(ranked.OrderByDescending(r => r.Score))
                .Where(id => !expanded.Contains(id)).Take(o.NextHopFrontier)];
        }

        // Services reached but never expanded still need whoever owns and leads them.
        List<string> unexpanded = [.. Endpoints(kept)
            .Where(id => id.StartsWith("service:", StringComparison.Ordinal) && !expanded.Contains(id))];
        if (unexpanded.Count > 0)
            kept.AddRange(NeighbourhoodRanker.CapPerEntity(
                await store.GetNeighbourhoodAsync(unexpanded, PinnedKinds, o.FetchPerEntity, pinnedOnly: true, ct),
                seeds.Similarity, seedIds, o.MaxRelationshipsPerEntity));

        return [.. kept.DistinctBy(r => (r.Relationship.SourceId, r.Relationship.TargetId, r.Relationship.Kind))
                       .OrderByDescending(r => r.Pinned).ThenByDescending(r => r.InNetwork)];
    }

    private static IEnumerable<string> Endpoints(IEnumerable<RankedEdge> edges) =>
        edges.SelectMany(r => new[] { r.Relationship.SourceId, r.Relationship.TargetId }).Distinct();
}
