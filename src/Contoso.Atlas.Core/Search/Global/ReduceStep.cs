using System.Text;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Global;

/// <summary>A global answer: text with unsupplied handles stripped, resolved citations, points cut at the reduce budget.</summary>
public sealed record GlobalAnswer(string Text, IReadOnlyList<Citation> Citations, int Cut, int Unsupplied)
{
    public const string RefusalLine = "not found in the indexed documents";

    public bool IsNotFound { get; init; }

    public string? ProbeFailure { get; init; }

    public static GlobalAnswer NotFound(string question, int points) =>
        new(RefusalLine, [], points, 0) { IsNotFound = true };
}

/// <summary>
/// Chapter 14's resolver with two links in front: a finding leads to the text-unit ids Chapter 12 stored with it, and
/// each unit to a DOC- id, section paths and pages.
/// </summary>
public sealed class FindingCitationResolver(IGraphStore store)
{
    public async Task<IReadOnlyList<Citation>> ResolveAsync(IReadOnlyList<FindingRef> findings, CancellationToken ct)
    {
        var reports = (await store.GetCommunityReportsAsync(ct)).Reports.ToDictionary(r => r.CommunityId, StringComparer.Ordinal);
        var unitIds = new Dictionary<FindingRef, IReadOnlyList<string>>();
        foreach (var f in findings)
            if (reports.TryGetValue(f.CommunityId, out var report) && f.FindingIndex < report.Findings.Count)
                unitIds[f] = report.Findings[f.FindingIndex].TextUnitIds;
        var units = (await store.GetTextUnitsAsync([.. unitIds.Values.SelectMany(u => u).Distinct()], ct))
            .ToDictionary(u => u.Id, StringComparer.Ordinal);
        return [.. unitIds.SelectMany(p => p.Value.Where(units.ContainsKey).Select(id => units[id])
                .Select(u => new Citation(p.Key.ToString(), u.DocumentId, u.SectionPaths, u.FirstPage, u.LastPage)))
            .DistinctBy(c => (c.DocumentId, string.Join(";", c.SectionPaths), c.FirstPage))];
    }
}

/// <summary>Chapter 17: the reduce prompt for a set of points, its P handles and the row each handle names.</summary>
public sealed record ReducePrepared(IReadOnlyList<ChatMessage> Messages, IReadOnlyDictionary<string, MapPoint> Handles,
    IReadOnlyDictionary<string, string> Rows, string RowsText, int Cut, int EstimatedTokens);

/// <summary>Listing 15.5: sort the surviving points, fill the reduce budget lowest-score-last, answer and resolve citations.</summary>
public sealed partial class ReduceStep(
    [FromKeyedServices("answering")] IChatClient answering, GlobalPrompts prompts, TruncationProbe probe,
    TokenCounter tokens, FindingCitationResolver findingCitations, IOptions<GlobalSearchOptions> options)
{
    private const int LoadedContext = 16384;

    /// <summary>The map step's options with room for the 400-word answer.</summary>
    public ChatOptions ReduceOptions => new() { MaxOutputTokens = options.Value.ReduceReserveTokens };

    public Task<GlobalAnswer> ReduceAsync(string question, IReadOnlyList<MapPoint> points, int budget, CancellationToken ct) =>
        ReduceAsync(question, points, budget, rebuilt: false, ct);

    /// <summary>
    /// Chapter 17: the reduce input without the call: P rows by score, lowest scores cut first, and the handle map; null
    /// when no point fits (the answer is the refusal line).
    /// </summary>
    public ReducePrepared? Prepare(string question, IReadOnlyList<MapPoint> points, int budget)
    {
        var handles = new Dictionary<string, MapPoint>();
        var rowText = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new StringBuilder();
        int used = 0;
        foreach (MapPoint point in points.OrderByDescending(p => p.Score)
                                         .ThenBy(p => p.Batch).ThenBy(p => p.Position))
        {
            string handle = $"P{handles.Count + 1}";
            string row = $"{handle} | score {point.Score} | {Neutralize(point.Description)}\n";
            int cost = tokens.Count(row);
            if (used + cost > budget) break;                     // lowest scores are cut first
            handles[handle] = point;
            rowText[handle] = row.TrimEnd('\n');
            rows.Append(row);
            used += cost;
        }
        if (handles.Count == 0) return null;
        var messages = prompts.RenderReduce(rows.ToString(), question);
        return new ReducePrepared(messages, handles, rowText, rows.ToString(), points.Count - handles.Count,
            tokens.Count(messages[0].Text));
    }

    /// <summary>Chapter 17: citations for an answer the reduce prompt produced, through the findings its P handles carry.</summary>
    public async Task<GlobalAnswer> ResolveAsync(string question, string text, ReducePrepared prepared, int points, CancellationToken ct)
    {
        List<string> cited = [.. Handle().Matches(text).Select(m => m.Groups["h"].Value).Distinct()];
        List<FindingRef> findings = [.. cited.Where(prepared.Handles.ContainsKey)
                                             .SelectMany(h => prepared.Handles[h].Findings).Distinct()];
        if (findings.Count == 0) return GlobalAnswer.NotFound(question, points);

        IReadOnlyList<Citation> citations = await findingCitations.ResolveAsync(findings, ct);
        return new GlobalAnswer(StripUnsupplied(text, prepared.Handles), citations,
                                prepared.Cut, Unsupplied: cited.Count(h => !prepared.Handles.ContainsKey(h)));
    }

    private async Task<GlobalAnswer> ReduceAsync(
        string question, IReadOnlyList<MapPoint> points, int budget, bool rebuilt, CancellationToken ct)
    {
        if (Prepare(question, points, budget) is not { } prepared) return GlobalAnswer.NotFound(question, points.Count);

        ChatResponse response = await answering.GetResponseAsync(
            prepared.Messages, ReduceOptions, ct);
        // probe check; on a suspect verdict, rebuild once at three-quarters of the budget
        var verdict = probe.Check(prepared.EstimatedTokens, response.Usage?.InputTokenCount, LoadedContext);
        if (verdict.Suspect)
            return rebuilt
                ? GlobalAnswer.NotFound(question, points.Count) with { ProbeFailure = verdict.Reason }
                : await ReduceAsync(question, points, budget * 3 / 4, rebuilt: true, ct);
        return await ResolveAsync(question, response.Text, prepared, points.Count, ct);
    }

    /// <summary>
    /// Removes P handles the context didn't supply, with the same pattern as <see cref="Handle"/>; a bracket left empty
    /// disappears and a list keeps its supplied handles.
    /// </summary>
    public static string StripUnsupplied(string text, IReadOnlyDictionary<string, MapPoint> handles)
    {
        var stripped = Handle().Replace(text, m => handles.ContainsKey(m.Groups["h"].Value) ? m.Value : "");
        stripped = EmptyListItem().Replace(stripped, "");
        stripped = LeadingComma().Replace(stripped, "[");
        stripped = TrailingComma().Replace(stripped, "]");
        return EmptyBrackets().Replace(stripped, "");
    }

    /// <summary>The cited-point pattern: every P handle inside square brackets, alone ([P1][P4]) or in a list ([P1, P4]).</summary>
    [GeneratedRegex(@"(?<=\[(?:P\d+\s*,\s*)*)(?<h>P\d+)(?=(?:\s*,\s*P\d+)*\])")]
    public static partial Regex Handle();

    public static string Neutralize(string text) => GlobalPrompts.Field(text);

    [GeneratedRegex(@",\s*(?=,)")] private static partial Regex EmptyListItem();
    [GeneratedRegex(@"\[\s*,\s*")] private static partial Regex LeadingComma();
    [GeneratedRegex(@",\s*\]")] private static partial Regex TrailingComma();
    [GeneratedRegex(@"\[\s*\]")] private static partial Regex EmptyBrackets();
}
