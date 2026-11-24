using System.Collections.Concurrent;
using System.Diagnostics;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Core.Reports;

/// <summary>
/// Writes reports from the finest level up (Section 12.3): a leaf from its own rows; a parent from its raw rows, or,
/// when they don't fit, with its largest children's reports substituted one at a time. A structural failure is retried
/// once at three-quarters of the budget and then quarantined; a cut-off reply is never repaired. Each level is stored
/// before the next one up is built.
/// </summary>
public sealed class ReportGenerator(
    [FromKeyedServices("extraction")] IChatClient chat,
    ReportContextBuilder contexts,
    ReportPrompt prompt,
    TokenCounter counter,
    TruncationProbe probe,
    CitationResolver citations,
    IGraphStore store,
    IReportQuarantine quarantine,
    ReportRunLog runLog,
    ILogger<ReportGenerator> log,
    ScopedReportVariants? variants = null)
{
    const int LoadedContext = 8192;            // atlas-qwen3-8k; num_ctx and think=false come from Chapter 4's options layer
    const int MaxOutput = 1500;                // the output reserve O in Table 12.2

    public Task GenerateAsync(IReadOnlyList<GraphCommunity> communities, int contextBudget, CancellationToken ct) =>
        GenerateAsync(communities, communities.Select(c => c.Id).ToHashSet(StringComparer.Ordinal),
            new Dictionary<string, CommunityReport>(), contextBudget, null, ct);

    /// <summary>
    /// Chapter 13: generates only the communities in <paramref name="regenerate"/>, finest level first, inside the full
    /// <paramref name="hierarchy"/>. Reports in <paramref name="reused"/> (already stored under their current ids) stand
    /// in for children that weren't regenerated, so a parent can still substitute them. After each level is stored,
    /// <paramref name="levelWritten"/> receives every report written so far, so a resumed run can reuse them. Each
    /// community's calls run under its id as the cache scope. Returns the generated reports.
    /// </summary>
    public async Task<IReadOnlyList<CommunityReport>> GenerateAsync(IReadOnlyList<GraphCommunity> hierarchy,
        IReadOnlySet<string> regenerate, IReadOnlyDictionary<string, CommunityReport> reused, int contextBudget,
        Func<IReadOnlyList<CommunityReport>, CancellationToken, Task>? levelWritten, CancellationToken ct)
    {
        var done = new ConcurrentDictionary<string, CommunityReport>(reused);
        var generated = new ConcurrentDictionary<string, CommunityReport>();
        foreach (var level in hierarchy.Where(c => regenerate.Contains(c.Id)).GroupBy(c => c.Level).OrderByDescending(g => g.Key))
        {
            await Parallel.ForEachAsync(level,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },   // = OLLAMA_NUM_PARALLEL
                async (community, token) =>
                {
                    using var scope = CacheScope.Begin(community.Id);                          // Chapter 13
                    var children = hierarchy.Where(c => c.ParentId == community.Id)
                                            .OrderByDescending(c => c.EntityIds.Count).ToList();
                    var report = await TryGenerateAsync(community, children, done, contextBudget, token)
                              ?? await TryGenerateAsync(community, children, done, contextBudget * 3 / 4, token);
                    // Chapter 20: a mixed community also gets a variant built from what eng-all may see.
                    if (report is not null && variants is not null
                        && Security.DerivedVisibility.Classify(report.AclGroups) == Security.Exposure.Mixed)
                        report = report with
                        {
                            ScopedVariant = await TryGenerateAsync(community, children, done, contextBudget, token, scoped: true)
                                            ?? await TryGenerateAsync(community, children, done, contextBudget * 3 / 4, token, scoped: true),
                        };
                    if (report is null) await quarantine.WriteAsync(community.Id, token);
                    else { done[community.Id] = report; generated[community.Id] = report; }
                });
            await store.UpsertCommunityReportsAsync(generated.Values.Where(r => r.Level == level.Key).ToList(), ct);
            if (levelWritten is not null) await levelWritten([.. generated.Values], ct);
        }
        return [.. generated.Values];
    }

    async Task<CommunityReport?> TryGenerateAsync(GraphCommunity community, List<GraphCommunity> children,
        IReadOnlyDictionary<string, CommunityReport> done, int budget, CancellationToken ct, bool scoped = false)
    {
        var graph = await LoadMembersAsync(community, ct);   // members and the edges between them
        if (scoped) graph = ScopedReportVariants.Visible(graph);   // Chapter 20: what an eng-all caller may see
        // A scoped parent substitutes its children's scoped variants (or shared reports), never their full reports.
        CommunityReport? Child(string id) => !done.TryGetValue(id, out var r) ? null : scoped ? ScopedReportVariants.ForEngAll(r) : r;
        var context = contexts.Build(graph.Entities, graph.Relationships, budget);
        int substitutedCount = 0;
        for (int k = 1; context.Trimmed && k <= children.Count; k++)
        {
            var substituted = children.Take(k).Where(c => Child(c.Id) is not null).ToList();
            var rest = graph.WithoutInternalTo(substituted);  // keeps cross-child relationships
            context = contexts.Build(rest.Entities, rest.Relationships,
                                     substituted.Select(c => Child(c.Id)!).ToList(), budget);
            substitutedCount = substituted.Count;
        }
        if (context.Trimmed) log.LogWarning("report.context-trimmed {Community}", community.Id);

        var messages = prompt.Render(context.Text);           // system and user ChatMessages
        int estimate = messages.Sum(m => counter.Count(m.Text));
        var clock = Stopwatch.StartNew();
        var response = await chat.GetResponseAsync<ReportDraft>(
            messages, new ChatOptions { MaxOutputTokens = MaxOutput }, cancellationToken: ct);
        var verdict = probe.Check(estimate, response.Usage?.InputTokenCount, LoadedContext);
        if (verdict.Suspect || response.FinishReason == ChatFinishReason.Length
            || !response.TryGetResult(out var draft) || draft is null)
        {
            var reason = verdict.Suspect ? $"probe: {verdict.Reason}"
                : response.FinishReason == ChatFinishReason.Length ? "output cut off at MaxOutputTokens"
                : "reply did not match the ReportDraft schema";
            log.LogWarning("report.failed {Community} at budget {Budget}: {Reason}", community.Id, budget, reason);
            Record(community, budget, clock, estimate, response, verdict, context, substitutedCount, $"failed: {reason}");
            return null;                                       // never repair a cut-off reply
        }
        var report = await citations.ResolveAsync(community, graph.Entities, draft, context, ct);   // Listing 12.5
        if (scoped && report is not null) report = await variants!.ScopeAsync(report, ct);
        Record(community, budget, clock, estimate, response, verdict, context, substitutedCount,
            report is null ? "failed: no finding kept a citable source" : scoped ? "written (scoped variant)" : "written");
        return report;
    }

    /// <summary>Chapter 9's GetNeighbourhoodAsync with one hop, cut to the members and the relationships between them.</summary>
    private async Task<MemberGraph> LoadMembersAsync(GraphCommunity community, CancellationToken ct)
    {
        var members = community.EntityIds.ToHashSet(StringComparer.Ordinal);
        var neighbourhood = await store.GetNeighbourhoodAsync(
            new NeighbourhoodQuery(community.EntityIds, 1, new HashSet<string>(), int.MaxValue), ct);
        return new MemberGraph(
            [.. neighbourhood.Entities.Where(e => members.Contains(e.Id))],
            [.. neighbourhood.Relationships.Where(r => members.Contains(r.SourceId) && members.Contains(r.TargetId))]);
    }

    private void Record(GraphCommunity community, int budget, Stopwatch clock, int estimate, ChatResponse response,
        ProbeVerdict verdict, ReportContext context, int substituted, string outcome) =>
        runLog.Call(new ReportCall(community.Id, community.Level, budget, clock.Elapsed.TotalSeconds, estimate,
            response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, verdict.Suspect ? $"suspect: {verdict.Reason}" : "ok",
            response.FinishReason?.Value, context.Trimmed, substituted, outcome));
}
