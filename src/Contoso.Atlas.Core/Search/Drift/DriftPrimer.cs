using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Global;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Drift;

/// <summary>Loads stored reports in the order of the vector hits that named them (wraps GetCommunityReportsAsync).</summary>
public sealed class DriftReportLoader(IGraphStore store, Security.DerivedVisibilityFilter? visibility = null)
{
    public async Task<IReadOnlyList<CommunityReport>> LoadInOrderAsync(IReadOnlyList<VectorHit> hits, CancellationToken ct)
    {
        var set = await store.GetCommunityReportsAsync(ct);
        if (visibility is not null && AccessScope.Current is { } caller) set = visibility.Apply(set, caller.Groups);   // Chapter 20
        var reports = set.Reports.ToDictionary(r => r.CommunityId, StringComparer.Ordinal);
        return [.. hits.Where(h => reports.ContainsKey(h.Id)).Select(h => reports[h.Id])];
    }
}

/// <summary>prompts/drift-primer@v1.txt (Listing 16.1).</summary>
public sealed class DriftPrimerPrompt(string template)
{
    public const string FileName = "drift-primer@v1.txt";

    public static DriftPrimerPrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, FileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Template => template;

    /// <summary>The fold's reports rendered whole (explanations included) under F handles, and the handle map.</summary>
    public (List<ChatMessage> Messages, string Text, Dictionary<string, FindingRef> Handles) Render(IReadOnlyList<CommunityReport> fold, string question)
    {
        var handles = new Dictionary<string, FindingRef>(StringComparer.Ordinal);
        var reports = new StringBuilder();
        foreach (var report in fold) reports.Append(GlobalPrompts.RenderReport(report, handles.Count + 1, handles)).Append('\n');
        var text = template.Replace("{{question}}", question.Trim(), StringComparison.Ordinal)
                           .Replace("{{reports}}", reports.ToString().TrimEnd('\n'), StringComparison.Ordinal);
        return ([new ChatMessage(ChatRole.User, text)], text, handles);
    }
}

public sealed record PrimerDraft(
    [property: Description("The answer from the reports, under 200 words, citing finding handles such as [F3]")] string Answer,
    [property: Description("0-100: how well the reports answer the question")] int Score,
    [property: Description("At most three standalone follow-up questions")] List<string> FollowUps);

/// <summary>
/// The primer (Section 16.2): rank report vectors by similarity to the question, read the top PrimerReports in
/// PrimerFolds calls filled round-robin by rank, and apply Chapter 15's map-step checks under the primer prompt.
/// </summary>
public sealed partial class DriftPrimer(
    IVectorIndex vectors, EmbeddingSpace space, DriftReportLoader reports, DriftPrimerPrompt prompt,
    [FromKeyedServices("answering")] IChatClient answering, TruncationProbe probe, TokenCounter tokens,
    FindingCitationResolver findingCitations, DriftTrace trace, IOptions<DriftSearchOptions> driftOptions, IOptions<AtlasOptions> atlas)
{
    private const int LoadedContext = 16384;

    private DriftSearchOptions options => driftOptions.Value;

    private ParallelOptions Slots(CancellationToken ct) =>
        new() { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = ct };

    public async Task<IReadOnlyList<IntermediateAnswer>> PrimeAsync(
        string question, ReadOnlyMemory<float> questionVector, CancellationToken ct)
    {
        await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(
            vectors, VectorTarget.CommunityReports, space, ct);
        var hits = new List<VectorHit>();
        await foreach (VectorHit hit in vectors.SearchAsync(
            VectorTarget.CommunityReports, questionVector, options.PrimerReports, ct))
            hits.Add(hit);
        var ranked = await reports.LoadInOrderAsync(hits, ct);

        var folds = ranked
            .Select((report, rank) => (report, fold: rank % options.PrimerFolds))
            .GroupBy(x => x.fold, x => x.report)
            .Select(g => g.ToList())
            .ToList();

        var answers = new IntermediateAnswer?[folds.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, folds.Count), Slots(ct),
            async (i, token) => answers[i] = await FoldAsync(question, folds[i], token));
        return answers.OfType<IntermediateAnswer>().ToList();
    }

    /// <summary>
    /// One fold: fit it to the budget (reports that don't fit are unread), call, check. A structural failure splits the
    /// fold once and keeps the better half's answer; a second failure drops it and counts its reports as unread.
    /// </summary>
    private async Task<IntermediateAnswer?> FoldAsync(string question, List<CommunityReport> fold, CancellationToken ct)
    {
        int budget = (int)Math.Floor((LoadedContext - options.PrimerReserveTokens) / atlas.Value.Search.TokenizerRatio);
        while (fold.Count > 1 && tokens.Count(prompt.Render(fold, question).Text) > budget)
        {
            fold.RemoveAt(fold.Count - 1);
            trace.Unread(1);
        }

        string id = $"fold:{fold.FirstOrDefault()?.CommunityId}";
        var first = await CallAsync(question, fold, id, ct);
        if (first.Answer is not null || first.Structural is null) return first.Answer;
        if (fold.Count < 2) { trace.Unread(fold.Count); return null; }

        int half = fold.Count / 2;
        IntermediateAnswer? best = null;
        foreach (var (part, suffix) in new[] { (fold.Take(half).ToList(), "a"), (fold.Skip(half).ToList(), "b") })
        {
            var retry = await CallAsync(question, part, $"{id}{suffix}", ct);
            if (retry.Structural is not null) trace.Unread(part.Count);
            if (retry.Answer is { } a && (best is null || a.Score > best.Score)) best = a;
        }
        return best;
    }

    private async Task<(IntermediateAnswer? Answer, string? Structural)> CallAsync(
        string question, IReadOnlyList<CommunityReport> fold, string id, CancellationToken ct)
    {
        var (messages, text, handles) = prompt.Render(fold, question);
        var clock = Stopwatch.StartNew();
        var response = await answering.GetResponseAsync<PrimerDraft>(messages,
            new ChatOptions { MaxOutputTokens = options.PrimerReserveTokens }, cancellationToken: ct);
        var verdict = probe.Check(tokens.Count(text), response.Usage?.InputTokenCount, LoadedContext);
        string? structural = verdict.Suspect ? verdict.Reason
            : response.FinishReason == ChatFinishReason.Length || !response.TryGetResult(out var parsed) || parsed is null ? "length-or-unparseable"
            : null;
        trace.Call(new DriftCall("fold", 0, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount,
            clock.Elapsed.TotalSeconds, structural ?? "ok"));
        if (structural is not null || !response.TryGetResult(out var draft) || draft is null) return (null, structural ?? "unparseable");

        // Content checks drop only the bad item: an out-of-range score drops the answer, an unsupplied handle drops itself.
        if (draft.Score is < 0 or > 100 || string.IsNullOrWhiteSpace(draft.Answer) || draft.Score == 0) return (null, null);
        var cited = FindingHandle().Matches(draft.Answer).Select(m => m.Groups["h"].Value).Distinct().ToList();
        var findings = cited.Where(handles.ContainsKey).Select(h => handles[h]).Distinct().ToList();
        var shown = FindingHandle().Replace(draft.Answer, m => handles.ContainsKey(m.Groups["h"].Value) ? m.Value : "");
        var citations = findings.Count == 0 ? [] : await findingCitations.ResolveAsync(findings, ct);
        var followUps = (draft.FollowUps ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).Take(3).ToList();
        return (new IntermediateAnswer(id, "primer", 0, question, shown.Trim(), draft.Score, followUps, citations), null);
    }

    [GeneratedRegex(@"\[(?<h>F\d+)\]")]
    private static partial Regex FindingHandle();
}
