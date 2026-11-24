using System.Text.Json.Serialization;
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Drift;
using Contoso.Atlas.Core.Search.Hybrid;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Search.Quality;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Routing;

/// <summary>
/// The body of POST /api/ask and POST /api/ask/{mode}. Seed and Temperature (Chapter 18) reach every answering call
/// and global search's ShuffleSeed for this question; omitted, Atlas:Llm:answering's values apply.
/// </summary>
public sealed record AskRequest(string Question, long? Seed = null, float? Temperature = null);

/// <summary>The citation gate's four counters, and how many sentences it kept.</summary>
public sealed record GateCounters(int Kept, int Unsupplied, int Unsupported, int Unanchored, int Uncited)
{
    public static GateCounters Of(GateResult r) => new(r.Kept.Count, r.Unsupplied, r.Unsupported, r.Unanchored, r.Uncited);

    public static GateCounters None { get; } = new(0, 0, 0, 0, 0);

    public override string ToString() =>
        $"kept {Kept} · unsupplied {Unsupplied} · unsupported {Unsupported} · unanchored {Unanchored} · uncited {Uncited}";
}

/// <summary>
/// Section 17.5's response: the answer (or the refusal line), the route with its reason, the seeds and documents that
/// were searched (only what the caller may see), the gate counters and the resolved citations. A decline names the
/// route it refused.
/// </summary>
public sealed record AskResponse(string Answer, RouteDecision Route, IReadOnlyList<string> Seeds,
    IReadOnlyList<string> SearchedDocuments, GateCounters Gate, IReadOnlyList<Citation> Citations, bool Refused, bool Declined)
{
    /// <summary>What Chapter 18's harness reads: ranked documents, the supplied context, the fusion trace. Not serialized.</summary>
    [JsonIgnore] public PreparedAnswer? Evidence { get; init; }

    /// <summary>The answering call's reported prompt tokens and the probe's verdict, when a call was made.</summary>
    public long? InputTokens { get; init; }

    public bool ProbeSuspect { get; init; }
}

/// <summary>
/// Who may use which mode. Until Chapter 20, global search and DRIFT are operator-only (and so is the vector baseline,
/// which indexes every document unfiltered); any other caller whose question routes there gets a decline that names
/// the route, never a silent fallback.
/// </summary>
public static class AskAccess
{
    public static IReadOnlySet<string> OperatorOnlyModes { get; } =
        new HashSet<string>(StringComparer.Ordinal) { AskModes.Global, AskModes.Drift, AskModes.Vector };

    /// <summary>
    /// Chapter 20: once derived artifacts respect access scope (scoped variants), eng-all callers may use local, global
    /// and DRIFT search; the vector baseline, which indexes every document unfiltered, stays an operator comparison.
    /// </summary>
    public static IReadOnlySet<string> OperatorOnlyModesWithScopedVariants { get; } =
        new HashSet<string>(StringComparer.Ordinal) { AskModes.Vector };

    /// <summary>The permission decline (Section 20.3): it names no withheld document and gives no count.</summary>
    public const string PermissionDecline = "declined: the answer isn't in documents your access covers";

    /// <summary>Null when the caller may use the mode; otherwise the decline text.</summary>
    public static string? Decline(string mode, AccessScope scope, bool scopedVariants = false) =>
        scope.Groups.Count == 0 ? "declined: the caller holds no access group"
        : (scopedVariants ? OperatorOnlyModesWithScopedVariants : OperatorOnlyModes).Contains(mode) && !scope.IsOperator
            ? $"declined: this question routes to {mode} search, which only operators holding both eng-all and fin-eng-restricted may use"
            : null;

    /// <summary>
    /// Chapter 20: a refusal becomes the permission decline when the visible context couldn't support an answer and the
    /// scope filter removed candidates; an absence refusal would wrongly tell the caller the documents say nothing.
    /// </summary>
    public static bool IsPermissionDecline(bool refused, PreparedAnswer prepared, AccessScope scope, bool scopedVariants) =>
        scopedVariants && refused && prepared.ScopeRemovedCandidates && !scope.IsOperator;
}

/// <summary>
/// Section 17.5: route, prepare in the chosen mode, make the answering call, then the shared ending. The truncation
/// probe allows one rebuild at three-quarters of the budget; the citation gate drops sentences that cite nothing
/// supplied or whose passages lack their anchors; if nothing survives, the answer is the refusal line with what was
/// searched. The vector baseline isn't gated. One instance per question (DRIFT's trace is scoped).
/// </summary>
public sealed class AskService(QuestionRouter router, IEnumerable<IAskMode> modes, CitationGate gate,
    [FromKeyedServices("answering")] IChatClient answering, TruncationProbe probe, TokenCounter tokens, ILogger<AskService> log,
    Security.DerivedVisibilityFilter? visibility = null)
{
    private bool ScopedVariants => visibility is not null;

    public const string RefusalLine = LocalAnswer.RefusalLine;
    private const int LoadedContext = 16384;   // atlas-qwen3-16k
    private readonly Dictionary<string, IAskMode> _modes = modes.ToDictionary(m => m.Name, StringComparer.Ordinal);

    public async Task<AskResponse> AnswerAsync(AskRequest request, AccessScope scope, string? mode, CancellationToken ct)
    {
        using var sampling = AnswerSampling.Use(request.Seed, request.Temperature);
        using var caller = AccessScope.Use(scope);                         // Chapter 20: global and DRIFT read it
        var route = await router.ChooseAsync(request.Question, mode, ct);
        if (AskAccess.Decline(route.Mode, scope, ScopedVariants) is { } decline)
        {
            log.LogInformation("ask.declined {Mode} {Scope}", route.Mode, scope);
            return new AskResponse(decline, route, [], [], GateCounters.None, [], Refused: false, Declined: true);
        }
        if (!_modes.TryGetValue(route.Mode, out var runner))
            throw new InvalidOperationException($"Mode '{route.Mode}' isn't registered.");

        var prepared = await runner.PrepareAsync(request.Question, scope, ct);
        if (prepared.Messages.Count == 0) return Refusal(route, prepared, GateCounters.None, scope);

        ChatResponse response;
        ProbeVerdict verdict;
        while (true)
        {
            response = await answering.GetResponseAsync(prepared.Messages, prepared.Options.Clone(), ct);
            int estimate = prepared.EstimatedTokens > 0 ? prepared.EstimatedTokens : tokens.Count(string.Concat(prepared.Messages.Select(m => m.Text)));
            verdict = probe.Check(estimate, response.Usage?.InputTokenCount, LoadedContext);
            if (!verdict.Suspect || prepared.RebuildAsync is null) break;
            log.LogWarning("ask.rebuild {Mode}: {Reason}", route.Mode, verdict.Reason);
            prepared = await prepared.RebuildAsync(ct);                     // once, at three-quarters of the budget
        }
        if (verdict.Suspect) return Refusal(route, prepared, GateCounters.None) with { ProbeSuspect = true, InputTokens = response.Usage?.InputTokenCount };

        var text = response.Text.Trim();
        if (!prepared.Gated)
        {
            var plain = prepared.Resolve(text);
            return new AskResponse(plain.Text, route, prepared.Seeds, prepared.SearchedDocuments, GateCounters.None, plain.Citations,
                Refused: text.StartsWith(RefusalLine, StringComparison.OrdinalIgnoreCase), Declined: false)
                { Evidence = prepared, InputTokens = response.Usage?.InputTokenCount };
        }

        if (text.StartsWith(RefusalLine, StringComparison.OrdinalIgnoreCase)) return Refusal(route, prepared, GateCounters.None, scope);
        GateResult result;
        using (var gateSpan = AtlasTelemetry.Search.StartActivity("gate"))
        {
            result = gate.Check(Sentences.Split(text), prepared.Supplied);
            gateSpan?.SetTag("atlas.gate.kept", result.Kept.Count);
            gateSpan?.SetTag("atlas.gate.dropped", result.Unsupplied + result.Unsupported + result.Uncited);
        }
        var counters = GateCounters.Of(result);
        log.LogInformation("gate {Mode} {Counters}", route.Mode, counters);
        if (result.Kept.Count == 0) return Refusal(route, prepared, counters, scope);

        var resolved = prepared.Resolve(string.Join(" ", result.Kept));
        if (resolved.Citations.Count == 0) return Refusal(route, prepared, counters, scope);
        return new AskResponse(resolved.Text, route, prepared.Seeds, prepared.SearchedDocuments, counters, resolved.Citations,
            Refused: false, Declined: false) { Evidence = prepared, InputTokens = response.Usage?.InputTokenCount };
    }

    /// <summary>The refusal line with what was searched: the route, the visible seeds and the visible documents.</summary>
    public static AskResponse Refusal(RouteDecision route, PreparedAnswer prepared, GateCounters counters) =>
        new(RefusalLine, route, prepared.Seeds, prepared.SearchedDocuments, counters, [], Refused: true, Declined: false)
            { Evidence = prepared };

    // Chapter 20: the refusal, or the permission decline when the scope filter removed candidates.
    private AskResponse Refusal(RouteDecision route, PreparedAnswer prepared, GateCounters counters, AccessScope scope) =>
        AskAccess.IsPermissionDecline(true, prepared, scope, ScopedVariants)
            ? Refusal(route, prepared, counters) with { Answer = AskAccess.PermissionDecline, Refused = false, Declined = true }
            : Refusal(route, prepared, counters);
}

public static class AskServiceCollectionExtensions
{
    /// <summary>
    /// Chapter 17: the hybrid legs (Atlas:Search:Hybrid), the router (router@v1 on the answering client), the citation
    /// gate with alias anchors, the four modes and the ask service, on top of local, global and DRIFT search. The
    /// vector mode embeds <paramref name="baselineCorpus"/> (Atlas:Baseline) on first use. Ask services are scoped:
    /// create one scope per question.
    /// </summary>
    public static IServiceCollection AddAtlasAsk(this IServiceCollection services, IConfiguration config,
        string promptsDirectory, string aliasFile, string baselineCorpus)
    {
        services.AddAtlasHybridSearch(config);
        services.AddAtlasDriftSearch(config, promptsDirectory, aliasFile);
        services.TryAddSingleton(_ => RouterPrompt.Load(promptsDirectory));
        services.TryAddSingleton<RuleRouter>();
        services.TryAddSingleton<RouterClassifier>();
        services.TryAddSingleton<QuestionRouter>();
        services.TryAddSingleton<IAnchorExtractor>(sp => new AliasAnchorExtractor(sp.GetRequiredService<AliasTable>()));
        services.TryAddSingleton<CitationGate>();
        services.TryAddSingleton<Security.DerivedVisibilityFilter>();      // Chapter 20: every graph mode applies Listing 20.2

        services.AddOptions<BaselineOptions>().Bind(config.GetSection("Atlas:Baseline"));
        services.TryAddSingleton<NaiveChunker>();
        services.TryAddSingleton(sp => new BaselineIndex(sp.GetRequiredService<NaiveChunker>(),
            sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(), sp.GetRequiredService<IOptions<BaselineOptions>>(),
            baselineCorpus, File.ReadAllText(Path.Combine(promptsDirectory, "baseline-answer@v1.txt"))));

        services.AddScoped<IAskMode, VectorAskMode>();
        services.AddScoped<IAskMode, LocalAskMode>();
        services.AddScoped<IAskMode, GlobalAskMode>();
        services.AddScoped<IAskMode, DriftAskMode>();
        services.TryAddScoped<AskService>();
        return services;
    }

    /// <summary>Chapter 17: the keyword and vector legs fused with the graph leg (Atlas:Search:Hybrid).</summary>
    public static IServiceCollection AddAtlasHybridSearch(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<HybridSearchOptions>().Bind(config.GetSection("Atlas:Search:Hybrid"))
            .Validate(o => o.CandidatesPerLeg > 0 && o.RrfK > 0, "Atlas:Search:Hybrid needs positive CandidatesPerLeg and RrfK.");
        services.TryAddSingleton<HybridRetriever>();
        return services;
    }
}
