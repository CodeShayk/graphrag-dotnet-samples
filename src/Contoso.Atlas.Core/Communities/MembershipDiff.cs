namespace Contoso.Atlas.Core.Communities;

/// <summary>One level's agreement between two runs, read both ways.</summary>
public sealed record LevelAgreement(int Level, int CommunitiesA, int CommunitiesB, double AToB, double BToA);

/// <summary>Compares two partitions by membership, the Jaccard similarity of Chapter 5 applied to sets of entity ids.</summary>
public static class MembershipDiff
{
    public static double WeightedBestMatch(
        IReadOnlyList<HashSet<string>> from, IReadOnlyList<HashSet<string>> to)
    {
        double sum = 0; int members = 0;
        foreach (var a in from)
        {
            double best = 0;
            foreach (var b in to)
            {
                int shared = a.Count(b.Contains);
                if (shared > 0)
                    best = Math.Max(best, (double)shared / (a.Count + b.Count - shared));
            }
            sum += best * a.Count;           // weight each community by its members
            members += a.Count;
        }
        return members == 0 ? 1.0 : sum / members;
    }

    /// <summary>Level 0 with level 0 and so on down: one score per level and direction.</summary>
    public static IReadOnlyList<LevelAgreement> ByLevel(IReadOnlyList<GraphCommunity> a, IReadOnlyList<GraphCommunity> b)
    {
        static List<HashSet<string>> At(IEnumerable<GraphCommunity> run, int level) =>
            [.. run.Where(c => c.Level == level).Select(c => c.EntityIds.ToHashSet(StringComparer.Ordinal))];

        return [.. a.Select(c => c.Level).Union(b.Select(c => c.Level)).Order().Select(level =>
        {
            var left = At(a, level);
            var right = At(b, level);
            return new LevelAgreement(level, left.Count, right.Count, WeightedBestMatch(left, right), WeightedBestMatch(right, left));
        })];
    }
}
