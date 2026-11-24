namespace Contoso.Atlas.Core.Resolution;

public sealed record RelationshipMention(string SourceId, string TargetId, string Description,
    int Strength, string TextUnitId, string DocumentId, int ChunkIndex, bool Flagged);

public sealed record ResolvedRelationship(string SourceId, string TargetId, double Weight,
    IReadOnlyList<string> Descriptions, IReadOnlySet<string> Provenance, bool Flagged);

public static class RelationshipAggregator
{
    public static IEnumerable<ResolvedRelationship> Aggregate(
        IEnumerable<RelationshipMention> mentions,
        Func<RelationshipMention, RelationshipMention, bool> readTwice)
    {
        foreach (var edge in mentions.Where(m => m.SourceId != m.TargetId)        // drop self-loops
                                     .GroupBy(m => PairKey(m.SourceId, m.TargetId)))  // either direction
        {
            var (source, target) = edge.GroupBy(m => (m.SourceId, m.TargetId))    // majority direction
                .OrderByDescending(d => d.Count()).ThenBy(d => d.Key.SourceId, StringComparer.Ordinal)
                .First().Key;

            var perUnit = edge.GroupBy(m => m.TextUnitId)
                              .Select(u => u.MaxBy(m => m.Strength)!)
                              .OrderBy(m => m.DocumentId, StringComparer.Ordinal)
                              .ThenBy(m => m.ChunkIndex).ToList();

            double weight = 0;
            for (var i = 0; i < perUnit.Count; i++)
                if (i == 0 || !readTwice(perUnit[i - 1], perUnit[i]))
                    weight += perUnit[i].Strength;

            yield return new ResolvedRelationship(source, target, weight,
                edge.Select(m => m.Description).Distinct().ToList(),
                edge.Select(m => m.TextUnitId).ToHashSet(), edge.Any(m => m.Flagged));
        }
    }

    private static (string, string) PairKey(string a, string b) =>
        string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
}
