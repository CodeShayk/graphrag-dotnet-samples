namespace Contoso.Atlas.Core.Evaluation;

public static class RetrievalMetrics
{
    // ranked: distinct document ids, in the order their first unit entered the context.
    public static double RecallAtK(IReadOnlyList<string> ranked, IReadOnlySet<string> relevant, int k) =>
        relevant.Count == 0 ? double.NaN
            : ranked.Take(k).Count(relevant.Contains) / (double)relevant.Count;

    public static double ReciprocalRank(IReadOnlyList<string> ranked, IReadOnlySet<string> relevant)
    {
        for (var i = 0; i < ranked.Count; i++)
            if (relevant.Contains(ranked[i])) return 1.0 / (i + 1);
        return 0.0;
    }

    public static double NdcgAtK(IReadOnlyList<string> ranked, IReadOnlyDictionary<string, int> grade, int k)
    {
        double dcg = 0;
        for (var i = 0; i < Math.Min(k, ranked.Count); i++)
            if (grade.TryGetValue(ranked[i], out var rel))
                dcg += (Math.Pow(2, rel) - 1) / Math.Log2(i + 2);

        var ideal = grade.Values.OrderDescending().Take(k)
            .Select((rel, i) => (Math.Pow(2, rel) - 1) / Math.Log2(i + 2)).Sum();
        return ideal == 0 ? double.NaN : dcg / ideal;
    }

    /// <summary>
    /// Global search's evidence coverage: the share of expected documents in the source-document lists of the reports
    /// whose map points reached the reduce. Weaker than recall: a report's list covers all of its members.
    /// </summary>
    public static double Coverage(IReadOnlyCollection<string> coverageDocuments, IReadOnlySet<string> relevant) =>
        relevant.Count == 0 ? double.NaN : relevant.Count(coverageDocuments.Contains) / (double)relevant.Count;

    /// <summary>Distinct document ids in first-seen order (a document's rank is the rank of its first unit).</summary>
    public static IReadOnlyList<string> Distinct(IEnumerable<string> documentsInOrder) =>
        [.. documentsInOrder.Distinct(StringComparer.Ordinal)];
}
