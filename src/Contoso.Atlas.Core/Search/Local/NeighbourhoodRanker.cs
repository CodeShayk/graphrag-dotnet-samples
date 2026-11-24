using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Search.Local;

public sealed record FetchedEdge(string FromId, string OtherId, GraphRelationship Relationship);
public sealed record RankedEdge(GraphRelationship Relationship, bool Pinned, bool InNetwork, double Score);

public static class NeighbourhoodRanker
{
    public static IReadOnlyList<RankedEdge> CapPerEntity(IEnumerable<FetchedEdge> edges,
        IReadOnlyDictionary<string, double> similarity, IReadOnlySet<string> seeds, int cap)
    {
        var kept = new Dictionary<(string, string, string), RankedEdge>();
        foreach (var group in edges.GroupBy(e => e.FromId))
        {
            var ranked = group.Select(e => new RankedEdge(e.Relationship,
                Pinned: e.FromId.StartsWith("service:", StringComparison.Ordinal)
                        && e.Relationship.Kind is "OWNS" or "LEADS",          // one holder per timeline, service side (Chapter 8)
                InNetwork: seeds.Contains(e.Relationship.SourceId) && seeds.Contains(e.Relationship.TargetId),
                Score: similarity.GetValueOrDefault(e.OtherId) * Math.Log(1 + e.Relationship.Weight))).ToList();

            var capped = ranked.Where(r => !r.Pinned)
                .OrderByDescending(r => r.InNetwork).ThenByDescending(r => r.Score)
                .ThenByDescending(r => r.Relationship.Weight)
                .ThenBy(r => r.Relationship.SourceId, StringComparer.Ordinal)
                .ThenBy(r => r.Relationship.TargetId, StringComparer.Ordinal)
                .Take(cap);

            foreach (RankedEdge r in ranked.Where(r => r.Pinned).Concat(capped))
                kept.TryAdd((r.Relationship.SourceId, r.Relationship.TargetId, r.Relationship.Kind), r);
        }
        return [.. kept.Values.OrderByDescending(r => r.Pinned)
                              .ThenByDescending(r => r.InNetwork).ThenByDescending(r => r.Score)];
    }
}
