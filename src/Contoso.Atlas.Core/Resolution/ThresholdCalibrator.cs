namespace Contoso.Atlas.Core.Resolution;

public sealed record LabelledPair(string A, string B, bool Match);

public sealed record CalibrationReport(
    ResolutionThresholds Thresholds, int CalibrationPairs, int HeldOutPairs, int WrongMerges, int MissedMerges,
    IReadOnlyList<(LabelledPair Label, double Cosine)> SetBy);

/// <summary>
/// Sets the two decision bands from labelled pairs (Section 8.3). High is the lowest cosine above which every
/// supported labelled pair is a true match; Low is the cosine below which no true match falls. The pairs are split in
/// two with a fixed seed: one half sets the thresholds, the other reports wrong merges and missed merges.
/// </summary>
public static class ThresholdCalibrator
{
    public static ResolutionThresholds Fit(IReadOnlyList<(LabelledPair Label, CandidatePair Pair)> pairs)
    {
        var matches = pairs.Where(p => p.Label.Match).ToList();
        if (matches.Count == 0) throw new InvalidOperationException("Calibration needs at least one true match.");

        var low = matches.Min(p => p.Pair.Cosine);
        var supported = pairs.Where(p => p.Pair.Support).ToList();
        var falseSupported = supported.Where(p => !p.Label.Match).Select(p => p.Pair.Cosine).DefaultIfEmpty(double.NegativeInfinity).Max();
        var high = supported.Where(p => p.Label.Match && p.Pair.Cosine > falseSupported).Select(p => p.Pair.Cosine)
            .DefaultIfEmpty(1.0).Min();
        return new ResolutionThresholds(Math.Max(high, low), low);
    }

    public static CalibrationReport Calibrate(IReadOnlyList<(LabelledPair Label, CandidatePair Pair)> pairs, int seed)
    {
        var random = new Random(seed);
        var shuffled = pairs.OrderBy(p => p.Label.A, StringComparer.Ordinal).ThenBy(p => p.Label.B, StringComparer.Ordinal)
            .OrderBy(_ => random.Next()).ToList();
        var half = (shuffled.Count + 1) / 2;
        var (fit, heldOut) = (shuffled.Take(half).ToList(), shuffled.Skip(half).ToList());
        if (!fit.Any(p => p.Label.Match)) (fit, heldOut) = (shuffled, []);   // too few to split

        var thresholds = Fit(fit);
        var wrong = heldOut.Count(p => !p.Label.Match && CandidateScorer.Decide(p.Pair, thresholds) == CandidateDecision.Merge);
        var missed = heldOut.Count(p => p.Label.Match && CandidateScorer.Decide(p.Pair, thresholds) == CandidateDecision.KeepApart);
        var setBy = fit.Where(p => Math.Abs(p.Pair.Cosine - thresholds.High) < 1e-9 || Math.Abs(p.Pair.Cosine - thresholds.Low) < 1e-9)
            .Select(p => (p.Label, p.Pair.Cosine)).ToList();
        return new CalibrationReport(thresholds, fit.Count, heldOut.Count, wrong, missed, setBy);
    }
}
