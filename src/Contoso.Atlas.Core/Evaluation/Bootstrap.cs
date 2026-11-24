namespace Contoso.Atlas.Core.Evaluation;

public static class Bootstrap
{
    // scores[q] holds one question's comparison scores across runs (1, 0.5 or 0).
    public static (double Low, double High) Interval(
        IReadOnlyList<IReadOnlyList<double>> scores, int resamples = 2000, int seed = 42)
    {
        var rng = new Random(seed);
        var means = new double[resamples];
        for (var b = 0; b < resamples; b++)
        {
            double sum = 0; var n = 0;
            for (var i = 0; i < scores.Count; i++)
                foreach (var s in scores[rng.Next(scores.Count)]) { sum += s; n++; }
            means[b] = sum / n;
        }
        Array.Sort(means);
        return (means[(int)(0.025 * resamples)], means[(int)(0.975 * resamples) - 1]);
    }
}

/// <summary>Agreement between the judge and the labelled judgments in eval/judge-labels/.</summary>
public static class Agreement
{
    /// <summary>Cohen's kappa for nominal labels (the three-way pairwise verdict: 1, 2 or tie).</summary>
    public static double CohensKappa<T>(IReadOnlyList<(T A, T B)> pairs) where T : notnull
    {
        if (pairs.Count == 0) return double.NaN;
        double n = pairs.Count;
        double observed = pairs.Count(p => EqualityComparer<T>.Default.Equals(p.A, p.B)) / n;
        var categories = pairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToList();
        double expected = categories.Sum(c => pairs.Count(p => EqualityComparer<T>.Default.Equals(p.A, c)) / n
                                              * (pairs.Count(p => EqualityComparer<T>.Default.Equals(p.B, c)) / n));
        return expected == 1 ? (observed == 1 ? 1 : double.NaN) : (observed - expected) / (1 - expected);
    }

    /// <summary>
    /// Linearly weighted kappa for graded labels (groundedness 1 to 5): a near miss counts less than a far one.
    /// </summary>
    public static double WeightedKappa(IReadOnlyList<(int A, int B)> pairs, int min, int max)
    {
        if (pairs.Count == 0 || max <= min) return double.NaN;
        int k = max - min + 1;
        double n = pairs.Count;
        var rowTotals = new double[k];
        var colTotals = new double[k];
        double observed = 0;
        foreach (var (a, b) in pairs)
        {
            rowTotals[a - min]++;
            colTotals[b - min]++;
            observed += Math.Abs(a - b) / (double)(k - 1);
        }
        double expected = 0;
        for (int i = 0; i < k; i++)
            for (int j = 0; j < k; j++)
                expected += rowTotals[i] / n * (colTotals[j] / n) * Math.Abs(i - j) / (k - 1);
        observed /= n;
        return expected == 0 ? (observed == 0 ? 1 : double.NaN) : 1 - observed / expected;
    }
}
