using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Hybrid;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Local;

/// <summary>One local-search question end to end, with everything the lab prints.</summary>
public sealed record LocalSearchResult(string Question, SeedResult Seeds, LocalCandidates Candidates, LocalContext Context,
    LocalAnswer Answer, int FixedPromptTokens, bool Rebuilt);

/// <summary>Access scopes: the two ACL groups (Bible §7). An operator holds both.</summary>
public static class AccessScopes
{
    public const string EngAll = "eng-all";
    public const string Restricted = "fin-eng-restricted";

    public static IReadOnlySet<string> Operator { get; } = new HashSet<string>(StringComparer.Ordinal) { EngAll, Restricted };

    public static IReadOnlySet<string> Parse(string scope) => scope switch
    {
        "operator" or "all" => Operator,
        _ => scope.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal),
    };
}

/// <summary>
/// Chapter 14's pipeline: seeds, two capped hops, the three candidate pools, the budget from the loaded context and the
/// tokenizer ratio, the cited answer, and one rebuild at three-quarters of the budget when the probe is suspect.
/// Text units the caller's scope lacks are dropped; reports go only to callers holding fin-eng-restricted (Chapter
/// 12's interim rule), and their share then passes to text units. Entity and relationship descriptions are unfiltered
/// until Chapter 20.
/// </summary>
public sealed class LocalSearch(SeedFinder seeds, NeighbourhoodExpander expander, IGraphStore store, IVectorIndex vectors,
    LocalContextBuilder builder, LocalPrompt prompt, LocalAnswerer answerer, TokenCounter tokens, IOptions<AtlasOptions> options,
    HybridRetriever? hybrid = null, Security.DerivedVisibilityFilter? visibility = null)
{
    public const int LoadedContext = 16384;   // atlas-qwen3-16k

    /// <summary>Chapter 17: true when the hybrid legs (AddAtlasHybridSearch) fill the text-unit pool.</summary>
    public bool UsesHybrid => hybrid is { Enabled: true };

    public LocalPrompt Prompt => prompt;

    public async Task<LocalSearchResult> AskAsync(string question, IReadOnlySet<string> accessScope, CancellationToken ct)
    {
        var vector = await seeds.EmbedAsync(question, ct);
        var seedResult = await seeds.FindAsync(question, vector, ct);
        var candidates = await GatherAsync(question, seedResult, vector, accessScope, ct);
        int fixedTokens = prompt.FixedTokens(tokens, question);
        var budget = LocalBudget.For(options.Value.Search.Local, LoadedContext, options.Value.Search.TokenizerRatio, fixedTokens);

        var context = builder.Build(candidates, budget);
        var answer = await answerer.AnswerAsync(question, context, ct);
        bool rebuilt = false;
        if (answer.RetryReason is not null)
        {
            rebuilt = true;
            context = builder.Build(candidates, budget.Scaled(0.75));
            answer = await answerer.AnswerAsync(question, context, ct);
            if (answer.RetryReason is { } reason) answer = LocalAnswer.Refused(context.Searched, reason);
        }
        return new LocalSearchResult(question, seedResult, candidates, context, answer, fixedTokens, rebuilt);
    }

    /// <summary>
    /// Chapter 17: everything before the answering call (seeds, pools, budget), so the ask service can answer in one
    /// call, gate the result, or stream it (Chapter 19). The context is built from it with <see cref="Build"/>.
    /// </summary>
    public async Task<LocalPrepared> PrepareAsync(string question, IReadOnlySet<string> accessScope, CancellationToken ct)
    {
        var vector = await seeds.EmbedAsync(question, ct);
        SeedResult seedResult;
        using (var span = AtlasTelemetry.Search.StartActivity("local.seeds"))      // Chapter 19, Listing 19.7
        {
            // Chapter 20: a caller without every group seeds through the scoped embeddings of mixed entities.
            seedResult = await seeds.FindAsync(question, vector, ct, scoped: visibility is not null && !accessScope.Contains(AccessScopes.Restricted));
            span?.SetTag("atlas.seed.ids", seedResult.Seeds.Select(s => s.EntityId).ToArray());
            span?.SetTag("atlas.seed.via", seedResult.Seeds.Select(s => s.Via).ToArray());
        }
        LocalCandidates candidates;
        using (var span = AtlasTelemetry.Search.StartActivity("local.expand"))
        {
            candidates = await GatherAsync(question, seedResult, vector, accessScope, ct);
            span?.SetTag("atlas.pool.relationships", candidates.Edges.Count);
            span?.SetTag("atlas.pool.units", candidates.Units.Count);
            span?.SetTag("atlas.pool.reports", candidates.Reports.Count);
            span?.SetTag("atlas.pool.units_dropped_by_access", candidates.UnitsDroppedByAccess);
            if (candidates.Fusion is { } fusion) span?.SetTag("atlas.fusion.pinned", fusion.Pinned.Count);
        }
        using var budgetSpan = AtlasTelemetry.Search.StartActivity("local.budget");
        int fixedTokens = prompt.FixedTokens(tokens, question);
        var budget = LocalBudget.For(options.Value.Search.Local, LoadedContext, options.Value.Search.TokenizerRatio, fixedTokens);
        budgetSpan?.SetTag("atlas.budget.total", budget.Total);
        return new LocalPrepared(question, candidates, budget, fixedTokens);
    }

    public LocalContext Build(LocalCandidates candidates, LocalBudget budget) => builder.Build(candidates, budget);

    /// <summary>
    /// Chapter 17: Chapter 14's pools, with the text-unit pool replaced by the fused, pinned list when the hybrid legs
    /// are registered; <paramref name="question"/> feeds the keyword leg (a DRIFT follow-up passes its own text).
    /// </summary>
    public async Task<LocalCandidates> GatherAsync(string question, SeedResult seedResult, ReadOnlyMemory<float> vector,
        IReadOnlySet<string> accessScope, CancellationToken ct)
    {
        var candidates = await GatherAsync(seedResult, vector, accessScope, ct);
        if (hybrid is null || !hybrid.Enabled) return candidates;              // Atlas:Search:Hybrid:Enabled
        // (the visibility filter has run inside GatherAsync; the hybrid legs filter units by scope themselves)
        var (units, trace) = await hybrid.FuseAsync(question, candidates.Units, vector, accessScope, ct);
        return candidates with { Units = units, Fusion = trace };
    }

    /// <summary>Expands the seeds and gathers the three ranked pools for a question vector (Chapter 14's ranking).</summary>
    public async Task<LocalCandidates> GatherAsync(SeedResult seedResult, ReadOnlyMemory<float> vector,
        IReadOnlySet<string> accessScope, CancellationToken ct)
    {
        var o = options.Value.Search.Local;
        var edges = await expander.ExpandAsync(seedResult, ct);
        var seedIds = seedResult.Seeds.Select(s => s.EntityId).ToList();
        var entityIds = seedIds.Concat(edges.SelectMany(e => new[] { e.Relationship.SourceId, e.Relationship.TargetId }))
            .Distinct(StringComparer.Ordinal).ToList();
        var entities = (await store.GetNeighbourhoodAsync(new NeighbourhoodQuery(entityIds, 0, new HashSet<string>(), 0), ct))
            .Entities.ToDictionary(e => e.Id, StringComparer.Ordinal);

        var mentions = await store.GetMentionsAsync(seedIds, ct);
        var unitIds = edges.SelectMany(e => e.Relationship.TextUnitIds).Concat(mentions.Select(m => m.TextUnitId))
            .ToHashSet(StringComparer.Ordinal);
        var loaded = await store.GetTextUnitsAsync(unitIds, ct);
        var allowed = loaded.Where(u => accessScope.Contains(u.AclGroup)).ToList();

        var unitSimilarity = new Dictionary<string, double>(StringComparer.Ordinal);
        await foreach (var hit in vectors.SearchAsync(VectorTarget.TextUnits, vector, o.SimilarityPool, ct))
            unitSimilarity[hit.Id] = hit.Similarity;
        var units = LocalRanking.RankUnits(allowed, edges, mentions, seedResult, unitSimilarity);

        IReadOnlyList<Reports.CommunityReport> reports = [];
        if (visibility is not null)                                   // Chapter 20: reports by derived visibility
            reports = LocalRanking.RankReports(visibility.Apply(await store.GetCommunityReportsAsync(ct), accessScope), seedIds,
                entities.Keys.ToHashSet(StringComparer.Ordinal));
        else if (accessScope.Contains(AccessScopes.Restricted))
            reports = LocalRanking.RankReports(await store.GetCommunityReportsAsync(ct), seedIds,
                entities.Keys.ToHashSet(StringComparer.Ordinal));
        var gathered = new LocalCandidates(seedResult, edges, entities, units, reports, loaded.Count - allowed.Count);
        return visibility is null ? gathered : visibility.Apply(gathered, accessScope);   // Chapter 20
    }
}

/// <summary>Chapter 17: a local-search question up to the answering call.</summary>
public sealed record LocalPrepared(string Question, LocalCandidates Candidates, LocalBudget Budget, int FixedPromptTokens);

public static class LocalSearchServiceCollectionExtensions
{
    /// <summary>
    /// Registers local search: Atlas:Search options with the proportion check (validated at startup), the current
    /// embedding space, the alias table from <paramref name="aliasFile"/>, local-answer@v1 from
    /// <paramref name="promptsDirectory"/>, the truncation probe and the pipeline. Needs AddAtlasLlm (the keyed
    /// "answering" client and the embedder), AddAtlasGraphStore and AddAtlasEmbeddings.
    /// </summary>
    public static IServiceCollection AddAtlasLocalSearch(this IServiceCollection services, IConfiguration config,
        string promptsDirectory, string aliasFile)
    {
        services.AddOptions<AtlasOptions>()
            .Bind(config.GetSection(AtlasOptions.SectionName))
            .Validate(o => o.Search.Local.TextUnitProp + o.Search.Local.CommunityProp <= 1,
                "Atlas:Search:Local:TextUnitProp + CommunityProp must not exceed 1.")
            .ValidateOnStart();
        services.AddOptions<TruncationProbeOptions>().Bind(config.GetSection("Atlas:TruncationProbe"));
        services.TryAddSingleton<TruncationProbe>();
        services.AddAtlasChunking();
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value.Space);
        services.TryAddSingleton(_ => AliasTable.Load(aliasFile));
        services.TryAddSingleton(sp => LocalPrompt.Load(promptsDirectory, sp.GetRequiredService<IOptions<AtlasOptions>>().Value.Search.AsOf));
        services.TryAddSingleton<SeedFinder>();
        services.TryAddSingleton<NeighbourhoodExpander>();
        services.TryAddSingleton<LocalContextBuilder>();
        services.TryAddSingleton<LocalAnswerer>();
        services.TryAddSingleton<LocalSearch>();
        return services;
    }
}
