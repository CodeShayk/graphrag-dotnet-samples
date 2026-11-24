namespace Contoso.Atlas.Core.Search.Hybrid;

/// <summary>A fused text unit: its RRF score and the rank each leg gave it (1-based), kept for the trace.</summary>
public sealed record FusedUnit(string TextUnitId, double Score, IReadOnlyDictionary<string, int> Ranks);

/// <summary>Listing 17.4: reciprocal rank fusion over named legs, RRF(d) = Σ 1 / (k + rank), k = 60 by default.</summary>
public static class ReciprocalRankFusion
{
    public static IReadOnlyList<FusedUnit> Fuse(
        IReadOnlyDictionary<string, IReadOnlyList<string>> legs, int k = 60)
    {
        var ranks = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var (leg, ids) in legs)
            for (var i = 0; i < ids.Count; i++)
            {
                if (!ranks.TryGetValue(ids[i], out var byLeg))
                    ranks[ids[i]] = byLeg = new(StringComparer.Ordinal);
                byLeg.TryAdd(leg, i + 1);   // keep the best rank if a leg repeats an id
            }

        return ranks
            .Select(p => new FusedUnit(p.Key, p.Value.Values.Sum(r => 1.0 / (k + r)), p.Value))
            .OrderByDescending(f => f.Score)
            .ThenBy(f => f.TextUnitId, StringComparer.Ordinal)
            .ToList();
    }
}
