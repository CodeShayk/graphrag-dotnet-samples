namespace Contoso.Atlas.Core.Baseline;

public sealed record BaselineSummaryRow(
    string QuestionId, int K, int DistinctDocuments, double? SeenRatio, bool PossiblyTruncated, int UnsuppliedCitations);

public static class BaselineLogSummary
{
    // A loose bound: tokenizer mismatch moves the ratio a little; truncation moves it a lot.
    public const double MinSeenRatio = 0.8;

    public static BaselineSummaryRow Summarize(BaselineLogEntry e)
    {
        double? ratio = e.InputTokenCount is long seen && e.EstimatedPromptTokens > 0
            ? (double)seen / e.EstimatedPromptTokens
            : null;

        return new BaselineSummaryRow(
            e.QuestionId, e.K,
            e.Retrieved.Select(r => r.DocumentId).Distinct().Count(),
            ratio,
            ratio is null or < MinSeenRatio,
            e.UnsuppliedCitations.Count);
    }
}
