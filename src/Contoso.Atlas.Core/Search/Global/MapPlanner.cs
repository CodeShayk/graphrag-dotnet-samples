using Contoso.Atlas.Core.Reports;

namespace Contoso.Atlas.Core.Search.Global;

public sealed class GlobalSearchOptions                    // bound from Atlas:Search:Global
{
    public int Level { get; set; } = 1;
    public int DataMaxTokens { get; set; } = 12000;
    public int MapReserveTokens { get; set; } = 1500;
    public int ShuffleSeed { get; set; } = 42;
    public int MaxDegreeOfParallelism { get; set; } = 2;   // = OLLAMA_NUM_PARALLEL

    /// <summary>The reduce reply's reserve: room for the 400-word answer.</summary>
    public int ReduceReserveTokens { get; set; } = 1000;

    public DynamicSelectionOptions Dynamic { get; set; } = new();
}

/// <summary>Atlas:Search:Global:Dynamic: descend into the children of reports rated at least Threshold (0–5), to MaxLevel.</summary>
public sealed class DynamicSelectionOptions
{
    public int Threshold { get; set; } = 1;
    public int MaxLevel { get; set; } = 2;
}

/// <summary>A report rendered for the map step: its text with placeholder handles, measured in tiktoken tokens.</summary>
public sealed record RenderedReport(string CommunityId, int Level, CommunityReport Report, int Tokens)
{
    public bool Flagged => Report.Flags.Count > 0;
}

public sealed record MapBatch(int Index, IReadOnlyList<RenderedReport> Reports);

/// <summary>The packed batches, the lower bound ⌈Σ tokens ÷ X⌉ and the shuffle seed that decided the batching.</summary>
public sealed record MapPlan(IReadOnlyList<MapBatch> Batches, int LowerBound, int Seed)
{
    /// <summary>Packed batches plus one reduce call.</summary>
    public int PlannedCalls => Batches.Count + 1;
}

public static class MapPlanner
{
    public static int BatchBudget(GlobalSearchOptions o, int loadedContext, double ratio, int fixedPromptTokens) =>
        Math.Min(o.DataMaxTokens,
            (int)Math.Floor((loadedContext - o.MapReserveTokens) / ratio) - fixedPromptTokens);

    public static MapPlan Plan(IReadOnlyList<RenderedReport> reports, int budget, int seed)
    {
        RenderedReport[] order = [.. reports.OrderBy(r => r.CommunityId, StringComparer.Ordinal)];
        new Random(seed).Shuffle(order);                       // same seed, same batches
        var batches = new List<MapBatch>();
        var current = new List<RenderedReport>();
        int used = 0;
        foreach (RenderedReport report in order)
        {
            if (report.Tokens > budget)
                throw new InvalidOperationException($"{report.CommunityId} exceeds the batch budget alone.");
            if (used + report.Tokens > budget)
            {
                batches.Add(new MapBatch(batches.Count, current));
                current = [];
                used = 0;
            }
            current.Add(report);
            used += report.Tokens;
        }
        if (current.Count > 0) batches.Add(new MapBatch(batches.Count, current));

        int lowerBound = (int)Math.Ceiling(reports.Sum(r => r.Tokens) / (double)budget);
        return new MapPlan(batches, lowerBound, seed);
    }
}
