using System.Text;

namespace Contoso.Atlas.Core.Evaluation;

public static class AnswerPoints
{
    public static double Score(string answer, IReadOnlyList<string> points)
    {
        if (points.Count == 0) return double.NaN;
        var text = $" {Normalize(answer)} ";
        var matched = points.Count(p => p.Split('|').Any(alt => text.Contains($" {Normalize(alt)} ")));
        return matched / (double)points.Count;
    }

    public static string Normalize(string s)
    {
        var chars = s.Normalize(NormalizationForm.FormC).ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>The points the answer misses, so the report can print every one.</summary>
    public static IReadOnlyList<string> Missed(string answer, IReadOnlyList<string> points)
    {
        var text = $" {Normalize(answer)} ";
        return [.. points.Where(p => !p.Split('|').Any(alt => text.Contains($" {Normalize(alt)} ")))];
    }
}

/// <summary>
/// The checks for things that must not appear (Section 18.2). They skip the normalizer, so "99.95" keeps its decimal
/// point; a false alarm on an unrelated "25%" costs a look, a missed leak costs far more.
/// </summary>
public static class LeakCheck
{
    public static IReadOnlyList<string> Found(string answer, IReadOnlyList<string> mustNotContain) =>
        [.. mustNotContain.Where(term => answer.Contains(term, StringComparison.OrdinalIgnoreCase))];

    /// <summary>A refusal question passes only on the refusal line with no cited ids.</summary>
    public static bool RefusalPasses(string answer, int citations) =>
        citations == 0 && answer.TrimStart().StartsWith("not found in the indexed documents", StringComparison.OrdinalIgnoreCase);
}
