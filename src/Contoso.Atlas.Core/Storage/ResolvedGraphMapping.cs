using Resolved = Contoso.Atlas.Core.Resolution;

namespace Contoso.Atlas.Core.Storage;

/// <summary>Chapter 8's resolved graph in the storage contract's records, with one MENTIONS edge per (unit, entity).</summary>
public sealed record StorageGraph(
    IReadOnlyList<GraphEntity> Entities, IReadOnlyList<GraphRelationship> Relationships, IReadOnlyList<MentionEdge> Mentions,
    int SkippedMentions);

/// <summary>
/// Maps Chapter 8's <see cref="Resolved.ResolvedGraph"/> onto Listing 9.1's records. Entity flags are the Chapter 7
/// flags of the text units behind the entity; an entity Chapter 8 marked flagged whose units' flags aren't known keeps
/// the single flag <see cref="FlaggedWithoutDetail"/>. Relationships keep their stated interval. Mentions come from each
/// entity's text-unit provenance, restricted to the units being loaded.
/// </summary>
public static class ResolvedGraphMapping
{
    public const string FlaggedWithoutDetail = "flagged";

    public static StorageGraph ToStorage(
        Resolved.ResolvedGraph graph, IReadOnlySet<string> loadedUnitIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? unitFlags = null)
    {
        unitFlags ??= new Dictionary<string, IReadOnlyList<string>>();

        var entities = graph.Entities
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => new GraphEntity(e.Id, e.Name, e.Type, e.Description, e.Degree,
                [.. e.AclGroups.Distinct().Order(StringComparer.Ordinal)], Flags(e, unitFlags)) { ScopedDescription = e.ScopedDescription })
            .ToList();

        var relationships = graph.Relationships
            .OrderBy(r => r.SourceId, StringComparer.Ordinal).ThenBy(r => r.TargetId, StringComparer.Ordinal)
            .ThenBy(r => r.Kind, StringComparer.Ordinal)
            .Select(ToStorage)
            .ToList();

        int skipped = 0;
        var mentions = new List<MentionEdge>();
        foreach (var e in graph.Entities.OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            foreach (var unitId in e.TextUnitIds.Distinct().Order(StringComparer.Ordinal))
            {
                if (loadedUnitIds.Contains(unitId)) mentions.Add(new MentionEdge(unitId, e.Id));
                else skipped++;
            }
        }
        return new StorageGraph(entities, relationships, mentions, skipped);
    }

    public static GraphRelationship ToStorage(Resolved.GraphRelationship r) =>
        new(r.SourceId, r.TargetId, r.Kind, r.Description, r.Weight,
            [.. r.TextUnitIds.Distinct().Order(StringComparer.Ordinal)], r.ValidFrom, r.ValidTo)
        {
            AclGroups = [.. r.AclGroups.Distinct().Order(StringComparer.Ordinal)],   // Chapter 20: stored in both backends
            ScopedDescription = r.ScopedDescription,
            ScopedWeight = r.ScopedWeight,
        };

    private static IReadOnlyList<string> Flags(Resolved.GraphEntity e, IReadOnlyDictionary<string, IReadOnlyList<string>> unitFlags)
    {
        var flags = e.TextUnitIds.SelectMany(u => unitFlags.GetValueOrDefault(u) ?? [])
            .Distinct().Order(StringComparer.Ordinal).ToList();
        if (flags.Count == 0 && e.Flagged) flags.Add(FlaggedWithoutDetail);
        return flags;
    }
}
