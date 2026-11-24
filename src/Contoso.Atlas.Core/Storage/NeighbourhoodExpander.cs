namespace Contoso.Atlas.Core.Storage;

/// <summary>
/// The store-independent part of <see cref="IGraphStore.GetNeighbourhoodAsync"/>: a breadth-first walk over RELATED in
/// both directions, hop by hop, that admits a neighbour only when its type is in the query's type set (empty admits
/// all) and keeps at most <see cref="NeighbourhoodQuery.MaxRelationshipsPerEntity"/> relationships per expanded entity,
/// heaviest first (ties by neighbour id, then kind, ordinal). Each store supplies two lookups: entities by id and the
/// relationships touching a set of entities.
/// </summary>
public static class NeighbourhoodExpander
{
    public static async Task<Neighbourhood> ExpandAsync(
        NeighbourhoodQuery query,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<GraphEntity>>> loadEntities,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<GraphRelationship>>> loadRelationships,
        CancellationToken ct)
    {
        var seeds = query.SeedIds.Distinct().Order(StringComparer.Ordinal).ToList();
        var entities = (await loadEntities(seeds, ct)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var walked = new Dictionary<string, GraphRelationship>(StringComparer.Ordinal);
        var frontier = seeds.Where(entities.ContainsKey).ToList();

        for (int hop = 1; hop <= query.MaxHops && frontier.Count > 0; hop++)
        {
            ct.ThrowIfCancellationRequested();
            var touching = await loadRelationships(frontier, ct);
            var unknown = touching.SelectMany(r => new[] { r.SourceId, r.TargetId })
                .Where(id => !entities.ContainsKey(id)).Distinct().Order(StringComparer.Ordinal).ToList();
            var candidates = (await loadEntities(unknown, ct)).ToDictionary(e => e.Id, StringComparer.Ordinal);

            var next = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var id in frontier)
            {
                var kept = touching
                    .Where(r => r.SourceId == id || r.TargetId == id)
                    .Select(r => (Relationship: r, Other: r.SourceId == id ? r.TargetId : r.SourceId))
                    .Where(x => x.Other != id)
                    .Select(x => (x.Relationship, x.Other,
                                  Entity: entities.GetValueOrDefault(x.Other) ?? candidates.GetValueOrDefault(x.Other)))
                    .Where(x => x.Entity is not null
                                && (query.EntityTypes.Count == 0 || query.EntityTypes.Contains(x.Entity.Type)))
                    .OrderByDescending(x => x.Relationship.Weight)
                    .ThenBy(x => x.Other, StringComparer.Ordinal)
                    .ThenBy(x => x.Relationship.Kind, StringComparer.Ordinal)
                    .Take(query.MaxRelationshipsPerEntity);

                foreach (var (relationship, other, entity) in kept)
                {
                    walked.TryAdd(RelationshipKey.Of(relationship).ToString(), relationship);
                    if (entities.TryAdd(other, entity!)) next.Add(other);
                }
            }
            frontier = [.. next];
        }

        return new Neighbourhood(
            [.. entities.Values.OrderBy(e => e.Id, StringComparer.Ordinal)],
            [.. walked.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value)]);
    }
}
