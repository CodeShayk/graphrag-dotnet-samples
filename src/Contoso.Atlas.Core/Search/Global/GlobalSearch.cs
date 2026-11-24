using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Global;

/// <summary>Everything the answer's footer reports, so a silently dropped batch can't read as confidently as a full run.</summary>
public sealed record GlobalFooter(
    int PlannedMapCalls, int ActualMapCalls, int RatingCalls, int SplitBatches, int UnreadReports,
    int ZeroScore, int OutOfRange, int Unsupported, int UnsuppliedHandles, int CutAtReduce, int FlaggedReportsRead,
    int Seed, int LowerBound, int BatchBudget, int ReportsInCover)
{
    public override string ToString() =>
        $"map: planned {PlannedMapCalls}+1, actual {ActualMapCalls}+1 · rating {RatingCalls} · split batches {SplitBatches} · " +
        $"unread reports {UnreadReports} · flagged reports read {FlaggedReportsRead}\n" +
        $"points dropped: zero {ZeroScore}, out of range {OutOfRange}, unsupported {Unsupported} (unsupplied handles {UnsuppliedHandles}) · " +
        $"cut at reduce {CutAtReduce} · seed {Seed}";
}

public sealed record GlobalResult(string Question, GlobalAnswer Answer, MapPlan Plan, GlobalFooter Footer,
    IReadOnlyList<MapBatchResult> Batches);

/// <summary>
/// Global search (Sections 15.1 to 15.4): the level cover (or dynamic selection), a seeded plan at the batch budget,
/// map calls at MaxDegreeOfParallelism, one split on a structural failure, results sorted by batch so finishing order
/// can't change the reduce input, then the reduce. Run as an operator holding both scopes until Chapter 20.
/// </summary>
public sealed class GlobalSearch(IGraphStore store, GlobalPrompts prompts, MapStep map, ReduceStep reduce,
    DynamicSelector selector, IOptions<GlobalSearchOptions> globalOptions, IOptions<AtlasOptions> atlas, ILogger<GlobalSearch> log)
{
    public async Task<GlobalResult> AnswerAsync(string question, bool dynamic, CancellationToken ct)
    {
        var o = globalOptions.Value;
        double ratio = atlas.Value.Search.TokenizerRatio;
        var tree = new CommunityTree(await store.GetCommunityReportsAsync(ct));
        int ratingsBefore = selector.RatingCalls, callsBefore = map.Calls;

        IReadOnlyList<StoredReport> selected = dynamic ? await selector.SelectAsync(question, tree, ct) : tree.Cover(o.Level);
        var rendered = selected.Select(r => prompts.Measure(r.Report)).ToList();
        int budget = MapPlanner.BatchBudget(o, MapStep.LoadedContext, ratio, prompts.MapFixedTokens(question));
        var plan = MapPlanner.Plan(rendered, budget, o.ShuffleSeed);

        var results = new List<(int Order, MapBatchResult Result)>();
        int split = 0;
        await Parallel.ForEachAsync(plan.Batches,
            new ParallelOptions { MaxDegreeOfParallelism = o.MaxDegreeOfParallelism, CancellationToken = ct },
            async (batch, token) =>
            {
                var first = await map.RunBatchAsync(batch, question, token);
                if (first.Succeeded || batch.Reports.Count < 2)
                {
                    lock (results) results.Add((batch.Index * 2, first));
                    return;
                }
                Interlocked.Increment(ref split);                // structural failure: split in half, run each once
                log.LogWarning("global.split batch {Batch}: {Reason}", batch.Index, first.Failure);
                int half = batch.Reports.Count / 2;
                var halves = new[] { batch.Reports.Take(half).ToList(), batch.Reports.Skip(half).ToList() };
                for (int i = 0; i < 2; i++)
                {
                    var result = await map.RunBatchAsync(new MapBatch(batch.Index, halves[i]), question, token);
                    lock (results) results.Add((batch.Index * 2 + i, result));
                }
            });

        var ordered = results.OrderBy(r => r.Order).Select(r => r.Result).ToList();   // finishing order can't matter
        var points = ordered.Where(r => r.Succeeded).SelectMany(r => r.Points).ToList();
        var drops = new MapDrops();
        foreach (var r in ordered) drops.Add(r.Drops);
        foreach (var r in ordered.Where(r => r.Succeeded))
            if (r.Points.Count > 1 && r.Points.Select(p => p.Score).Distinct().Count() == 1)
                log.LogInformation("global.flat-scores batch {Batch}: every kept point scored {Score}", r.Batch.Index, r.Points[0].Score);

        int reduceBudget = Math.Min(o.DataMaxTokens,
            (int)Math.Floor((MapStep.LoadedContext - o.ReduceReserveTokens) / ratio) - prompts.ReduceFixedTokens(question));
        var answer = await reduce.ReduceAsync(question, points, reduceBudget, ct);

        var read = ordered.Where(r => r.Succeeded).SelectMany(r => r.Batch.Reports).ToList();
        var footer = new GlobalFooter(plan.Batches.Count, map.Calls - callsBefore, selector.RatingCalls - ratingsBefore, split,
            ordered.Where(r => !r.Succeeded).Sum(r => r.Batch.Reports.Count),
            drops.ZeroScore, drops.OutOfRange, drops.Unsupported, drops.UnsuppliedHandles, answer.Cut,
            read.Count(r => r.Flagged), plan.Seed, plan.LowerBound, budget, rendered.Count);
        return new GlobalResult(question, answer, plan, footer, ordered);
    }
}

public static class GlobalSearchServiceCollectionExtensions
{
    /// <summary>
    /// Registers global search: Atlas:Search:Global, the three prompts, the map and reduce steps, dynamic selection,
    /// the finding resolver and the root-cause classifier (on the extraction client). Needs AddAtlasLlm and
    /// AddAtlasGraphStore.
    /// </summary>
    public static IServiceCollection AddAtlasGlobalSearch(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<AtlasOptions>().Bind(config.GetSection(AtlasOptions.SectionName));
        services.AddOptions<GlobalSearchOptions>()
            .Bind(config.GetSection("Atlas:Search:Global"))
            .Validate(o => o.MaxDegreeOfParallelism > 0 && o.DataMaxTokens > 0 && o.Dynamic.Threshold is >= 0 and <= 5,
                "Atlas:Search:Global needs a positive MaxDegreeOfParallelism and DataMaxTokens and a Dynamic:Threshold from 0 to 5.");
        services.AddOptions<TruncationProbeOptions>().Bind(config.GetSection("Atlas:TruncationProbe"));
        services.TryAddSingleton<TruncationProbe>();
        services.AddAtlasChunking();
        services.TryAddSingleton(sp => GlobalPrompts.Load(promptsDirectory, sp.GetRequiredService<Chunking.TokenCounter>()));
        services.TryAddSingleton(_ => RootCausePrompt.Load(promptsDirectory));
        services.TryAddSingleton<MapStep>();
        services.TryAddSingleton<FindingCitationResolver>();
        services.TryAddSingleton<ReduceStep>();
        services.TryAddSingleton<DynamicSelector>();
        services.TryAddSingleton<GlobalSearch>();
        services.TryAddSingleton<RootCauseClassifier>();
        return services;
    }
}
