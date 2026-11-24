using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Search.Drift;
using Contoso.Atlas.Core.Search.Global;
using Contoso.Atlas.Core.Search.Hybrid;
using Contoso.Atlas.Core.Search.Local;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Routing;

/// <summary>An answer's text and the citations it resolves to.</summary>
public sealed record AnswerResolution(string Text, IReadOnlyList<Citation> Citations);

/// <summary>
/// Chapter 17: one question in one mode up to the answering call. The ask service makes the call once (or Chapter 19
/// streams it), gates the sentences against <see cref="Supplied"/>, then resolves the kept text's citations. Empty
/// <see cref="Messages"/> means retrieval found nothing to answer from, so the answer is a refusal without a call.
/// </summary>
public sealed class PreparedAnswer
{
    public required string Mode { get; init; }
    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];
    public ChatOptions Options { get; init; } = new();

    /// <summary>Each citable handle and the text the model saw for it (local R and S rows, global P rows, DRIFT D rows).</summary>
    public IReadOnlyDictionary<string, string> Supplied { get; init; } = new Dictionary<string, string>();

    /// <summary>False for the vector baseline, which stays unchanged for Chapter 18's comparison.</summary>
    public bool Gated { get; init; } = true;

    /// <summary>Seed entities the caller may see (a seed whose provenance is only restricted is left out).</summary>
    public IReadOnlyList<string> Seeds { get; init; } = [];

    /// <summary>The documents whose units reached the context, in scope only.</summary>
    public IReadOnlyList<string> SearchedDocuments { get; init; } = [];

    /// <summary>Chapter 18: documents in the order they entered the context (coverage documents for global search).</summary>
    public IReadOnlyList<string> RankedDocuments { get; init; } = [];

    /// <summary>Chapter 18: the context the answer was built from, for the groundedness judge.</summary>
    public string SuppliedContext { get; init; } = "";

    public int EstimatedTokens { get; init; }

    public HybridTrace? Fusion { get; init; }

    /// <summary>Chapter 20: the access-scope filter removed candidates this question would otherwise have read.</summary>
    public bool ScopeRemovedCandidates { get; init; }

    public Func<string, CancellationToken, Task<AnswerResolution>> ResolveAsync { get; init; } =
        (text, _) => Task.FromResult(new AnswerResolution(text, []));

    /// <summary>One rebuild at three-quarters of the budget when the truncation probe flags the call; null when the mode has none.</summary>
    public Func<CancellationToken, Task<PreparedAnswer>>? RebuildAsync { get; init; }
}

/// <summary>One answering mode behind the ask endpoints.</summary>
public interface IAskMode
{
    string Name { get; }
    Task<PreparedAnswer> PrepareAsync(string question, AccessScope scope, CancellationToken ct);
}

/// <summary>Local search (Chapter 14), with the fused text-unit pool when the hybrid legs are registered (Chapter 17).</summary>
public sealed class LocalAskMode(LocalSearch local, IOptions<AtlasOptions> options) : IAskMode
{
    public string Name => AskModes.Local;

    public async Task<PreparedAnswer> PrepareAsync(string question, AccessScope scope, CancellationToken ct)
    {
        var prepared = await local.PrepareAsync(question, scope.Groups, ct);
        return Build(prepared, scope, 1.0);
    }

    private PreparedAnswer Build(LocalPrepared p, AccessScope scope, double scale)
    {
        var context = local.Build(p.Candidates, scale == 1.0 ? p.Budget : p.Budget.Scaled(scale));
        return new PreparedAnswer
        {
            Mode = Name,
            Messages = context.Rows.Count == 0 ? [] : local.Prompt.Render(p.Question, context),
            Options = new ChatOptions { MaxOutputTokens = options.Value.Search.Local.AnswerReserveTokens },
            Supplied = context.Rows,
            Seeds = VisibleSeeds(p.Candidates, scope),
            SearchedDocuments = context.Searched.Documents,
            RankedDocuments = context.SourceDocuments,
            SuppliedContext = context.Text,
            Fusion = p.Candidates.Fusion,
            ScopeRemovedCandidates = p.Candidates.UnitsDroppedByAccess > 0,
            ResolveAsync = (text, _) => Task.FromResult(new AnswerResolution(text, LocalAnswerer.Resolve(text, context).Citations)),
            RebuildAsync = scale == 1.0 ? _ => Task.FromResult(Build(p, scope, 0.75)) : null,
        };
    }

    /// <summary>Seeds whose entity has at least one provenance group the caller holds; unknown entities are left out.</summary>
    public static IReadOnlyList<string> VisibleSeeds(LocalCandidates c, AccessScope scope) =>
        [.. c.Seeds.Seeds.Select(s => s.EntityId)
            .Where(id => scope.IsOperator || c.Entities.TryGetValue(id, out var e) && e.AclGroups.Any(scope.Groups.Contains))];
}

/// <summary>Global search (Chapter 15): the map calls in preparation, the reduce as the answering call.</summary>
public sealed class GlobalAskMode(GlobalSearch global, ReduceStep reduce) : IAskMode
{
    public string Name => AskModes.Global;

    public async Task<PreparedAnswer> PrepareAsync(string question, AccessScope scope, CancellationToken ct)
    {
        var mapped = await global.MapAsync(question, dynamic: false, ct);
        return Build(question, mapped, mapped.ReduceBudget, rebuild: true);
    }

    private PreparedAnswer Build(string question, GlobalMapped mapped, int budget, bool rebuild)
    {
        var read = mapped.ReadReports;
        var searched = read.Values.SelectMany(r => r.SourceDocumentIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (reduce.Prepare(question, mapped.Points, budget) is not { } prepared)
            return new PreparedAnswer { Mode = Name, SearchedDocuments = searched };

        // Coverage (Chapter 18): the source documents of the reports whose points reached the reduce.
        var coverage = prepared.Handles.Values.SelectMany(p => p.Findings).Select(f => f.CommunityId).Distinct()
            .Where(read.ContainsKey).SelectMany(id => read[id].SourceDocumentIds).Distinct(StringComparer.Ordinal).ToList();
        var findings = prepared.Handles.Values.SelectMany(p => p.Findings).Distinct()
            .Where(f => read.TryGetValue(f.CommunityId, out var r) && f.FindingIndex < r.Findings.Count)
            .Select(f => $"{f} | {read[f.CommunityId].Findings[f.FindingIndex].Summary} {read[f.CommunityId].Findings[f.FindingIndex].Explanation}");
        return new PreparedAnswer
        {
            Mode = Name,
            Messages = prepared.Messages,
            Options = reduce.ReduceOptions,
            Supplied = prepared.Rows,
            SearchedDocuments = searched,
            RankedDocuments = coverage,
            SuppliedContext = prepared.RowsText + "\n" + string.Join("\n", findings),
            EstimatedTokens = prepared.EstimatedTokens,
            ResolveAsync = async (text, ct) =>
            {
                var answer = await reduce.ResolveAsync(question, text, prepared, mapped.Points.Count, ct);
                return new AnswerResolution(answer.Text, answer.Citations);
            },
            RebuildAsync = rebuild ? _ => Task.FromResult(Build(question, mapped, budget * 3 / 4, rebuild: false)) : null,
        };
    }
}

/// <summary>DRIFT search (Chapter 16): the primer and follow-up rounds in preparation, the reduce as the answering call.</summary>
public sealed class DriftAskMode(DriftSearch drift, DriftReduce reduce) : IAskMode
{
    public string Name => AskModes.Drift;

    public async Task<PreparedAnswer> PrepareAsync(string question, AccessScope scope, CancellationToken ct)
    {
        var (primer, followUps) = await drift.GatherAsync(question, ct);
        var all = primer.Concat(followUps).ToList();
        var cited = all.SelectMany(a => a.Citations).Select(c => c.DocumentId).Distinct(StringComparer.Ordinal).ToList();
        if (reduce.Prepare(question, all) is not { } prepared)
            return new PreparedAnswer { Mode = Name, SearchedDocuments = cited };
        var ranked = prepared.Documents.OrderBy(p => int.Parse(p.Key[1..], System.Globalization.CultureInfo.InvariantCulture))
            .Select(p => p.Value.DocumentId).ToList();
        return new PreparedAnswer
        {
            Mode = Name,
            Messages = prepared.Messages,
            Options = reduce.Options,
            Supplied = prepared.Supplied,
            SearchedDocuments = cited,
            RankedDocuments = ranked,
            SuppliedContext = prepared.RowsText,
            EstimatedTokens = prepared.EstimatedTokens,
            ResolveAsync = (text, _) =>
            {
                var answer = DriftReduce.Resolve(text, prepared);
                return Task.FromResult(new AnswerResolution(answer.Text, answer.Citations));
            },
        };
    }
}

/// <summary>
/// The Chapter 2 vector baseline behind POST /api/ask/vector, unchanged for Chapter 18's comparison: top-k chunks,
/// baseline-answer@v1 and its [DOC-…#n] citations. It isn't gated, and the router never chooses it.
/// </summary>
public sealed class VectorAskMode(BaselineIndex index, IOptions<BaselineOptions> options) : IAskMode
{
    public string Name => AskModes.Vector;

    public async Task<PreparedAnswer> PrepareAsync(string question, AccessScope scope, CancellationToken ct)
    {
        var hits = await index.SearchAsync(question, options.Value.TopK, ct);
        string excerpts = string.Join("\n\n", hits.Select(h => $"[{h.Id}]\n{h.Text}"));
        var supplied = hits.ToDictionary(h => h.Id, h => h.Text, StringComparer.Ordinal);
        var documents = hits.Select(h => h.DocumentId).Distinct(StringComparer.Ordinal).ToList();
        return new PreparedAnswer
        {
            Mode = Name,
            Messages = [new ChatMessage(ChatRole.User, index.Template.Replace("{{excerpts}}", excerpts).Replace("{{question}}", question))],
            Supplied = supplied,
            Gated = false,
            SearchedDocuments = [.. documents.Order(StringComparer.Ordinal)],
            RankedDocuments = documents,
            SuppliedContext = excerpts,
            ResolveAsync = (text, _) => Task.FromResult(new AnswerResolution(text, [.. BaselineRag.FindCitations(text)
                .Where(supplied.ContainsKey)
                .Select(id => new Citation(id, id[..id.IndexOf('#')], [], null, null))])),
        };
    }
}
