using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Global;
using Contoso.Atlas.Core.Search.Local;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Drift;

/// <summary>The DRIFT answer: text with unsupplied D handles stripped, the documents it cites, answers cut at the budget.</summary>
public sealed record DriftAnswer(string Text, IReadOnlyList<Citation> Citations, int Cut, int Unsupplied)
{
    public bool IsNotFound { get; init; }

    public static DriftAnswer NotFound(int cut) => new(GlobalAnswer.RefusalLine, [], cut, 0) { IsNotFound = true };
}

/// <summary>prompts/drift-reduce@v1.txt (Example 16.2).</summary>
/// <summary>Chapter 17: the DRIFT reduce prompt, its D handles, and for each handle the rows that named its document.</summary>
public sealed record DriftReducePrepared(IReadOnlyList<ChatMessage> Messages, IReadOnlyDictionary<string, Citation> Documents,
    IReadOnlyDictionary<string, string> Supplied, string RowsText, int Cut, int EstimatedTokens);

public sealed class DriftReducePrompt(string template)
{
    public const string FileName = "drift-reduce@v1.txt";

    public static DriftReducePrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, FileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Fill(string points, string question) =>
        template.Replace("{{question}}", question.Trim(), StringComparison.Ordinal).Replace("{{points}}", points.TrimEnd('\n'), StringComparison.Ordinal);
}

/// <summary>
/// The reduce (Section 16.4): answers by score, highest first, their documents under short D handles; the lowest-scored
/// answers are cut first when the budget binds; any D handle not in the context is stripped and counted. One call, no
/// probe rebuild (so the ceiling is 8d + 7).
/// </summary>
public sealed partial class DriftReduce(
    [FromKeyedServices("answering")] IChatClient answering, DriftReducePrompt prompt, TokenCounter tokens, DriftTrace trace,
    IOptions<DriftSearchOptions> driftOptions, IOptions<AtlasOptions> atlas)
{
    private const int LoadedContext = 16384;

    public async Task<DriftAnswer> ReduceAsync(string question, IReadOnlyList<IntermediateAnswer> answers, CancellationToken ct)
    {
        if (Prepare(question, answers) is not { } prepared) return DriftAnswer.NotFound(answers.Count - KeptRows(question, answers));

        var clock = Stopwatch.StartNew();
        var response = await answering.GetResponseAsync(prepared.Messages, Options, ct);
        trace.Call(new DriftCall("reduce", 0, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, clock.Elapsed.TotalSeconds, "ok"));
        return Resolve(response.Text, prepared);
    }

    public ChatOptions Options => new() { MaxOutputTokens = driftOptions.Value.ReduceReserveTokens };

    private int KeptRows(string question, IReadOnlyList<IntermediateAnswer> answers) => Rows(question, answers).Kept;

    /// <summary>
    /// Chapter 17: the reduce prompt without the call: P rows by score with D handles for their documents, the D handle
    /// map, and for each D handle the rows that named it (what the model saw about that document). Null when nothing fits.
    /// </summary>
    public DriftReducePrepared? Prepare(string question, IReadOnlyList<IntermediateAnswer> answers)
    {
        var (rows, documents, supplied, kept) = Rows(question, answers);
        int cut = answers.Count - kept;
        if (kept == 0 || documents.Count == 0) return null;
        var byHandle = documents.ToDictionary(p => p.Value.Handle, p => p.Value.First, StringComparer.Ordinal);
        var text = prompt.Fill(rows, question);
        return new DriftReducePrepared([new ChatMessage(ChatRole.User, text)], byHandle, supplied, rows, cut, tokens.Count(text));
    }

    private (string Rows, Dictionary<string, (string Handle, Citation First)> Documents, Dictionary<string, string> Supplied, int Kept)
        Rows(string question, IReadOnlyList<IntermediateAnswer> answers)
    {
        int budget = (int)Math.Floor((LoadedContext - driftOptions.Value.ReduceReserveTokens) / atlas.Value.Search.TokenizerRatio)
                     - tokens.Count(prompt.Fill("", question));
        var documents = new Dictionary<string, (string Handle, Citation First)>(StringComparer.Ordinal);
        var supplied = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new StringBuilder();
        int used = 0, kept = 0;
        foreach (var a in answers.OrderByDescending(a => a.Score).ThenBy(a => a.Depth).ThenBy(a => a.Id, StringComparer.Ordinal))
        {
            var newDocs = a.Citations.Select(c => c.DocumentId).Distinct().Where(d => !documents.ContainsKey(d)).ToList();
            var handles = a.Citations.Select(c => c.DocumentId).Distinct()
                .Select(d => documents.TryGetValue(d, out var h) ? h.Handle : $"D{documents.Count + 1 + newDocs.IndexOf(d)}").ToList();
            var docs = string.Join(", ", a.Citations.Select(c => c.DocumentId).Distinct().Zip(handles, (d, h) => $"[{h}] {d}"));
            var row = $"P{kept + 1} | score {a.Score} | {GlobalPrompts.Field(Handles().Replace(a.Text, ""))} | documents: {(docs.Length == 0 ? "none" : docs)}\n";
            int cost = tokens.Count(row);
            if (used + cost > budget) break;                                   // the lowest-scored answers are cut first
            foreach (var d in newDocs) documents[d] = ($"D{documents.Count + 1}", a.Citations.First(c => c.DocumentId == d));
            foreach (var h in handles)
                supplied[h] = supplied.TryGetValue(h, out var before) ? before + "\n" + row.TrimEnd('\n') : row.TrimEnd('\n');
            rows.Append(row);
            used += cost;
            kept++;
        }
        return (rows.ToString(), documents, supplied, kept);
    }

    /// <summary>Chapter 17: citations for a reduce answer; unsupplied D handles are stripped and counted.</summary>
    public static DriftAnswer Resolve(string responseText, DriftReducePrepared prepared)
    {
        var byHandle = prepared.Documents;
        var cited = Handle().Matches(responseText).Select(m => m.Groups["h"].Value).Distinct().ToList();
        var citations = cited.Where(byHandle.ContainsKey).Select(h => byHandle[h] with { Handle = h }).ToList();
        if (responseText.Trim() == GlobalAnswer.RefusalLine || citations.Count == 0) return DriftAnswer.NotFound(prepared.Cut);
        var text = Handle().Replace(responseText, m => byHandle.ContainsKey(m.Groups["h"].Value) ? m.Value : "");
        text = EmptyBrackets().Replace(text.Replace(", ]", "]", StringComparison.Ordinal).Replace("[, ", "[", StringComparison.Ordinal), "");
        return new DriftAnswer(text, citations, prepared.Cut, cited.Count(h => !byHandle.ContainsKey(h)));
    }

    /// <summary>D handles in brackets, alone ([D1][D2]) or in a list ([D1, D2]).</summary>
    [GeneratedRegex(@"(?<=\[(?:D\d+\s*,\s*)*)(?<h>D\d+)(?=(?:\s*,\s*D\d+)*\])")]
    public static partial Regex Handle();

    [GeneratedRegex(@"\[[FSRP]\d+\]")]
    private static partial Regex Handles();

    [GeneratedRegex(@"\[\s*\]")]
    private static partial Regex EmptyBrackets();
}

public static class DriftSearchServiceCollectionExtensions
{
    /// <summary>
    /// Registers DRIFT search on top of local and global search: Atlas:Search:Drift, the three prompts, and the primer,
    /// local step, reduce and trace as scoped services (one trace per question: create a scope per question).
    /// </summary>
    public static IServiceCollection AddAtlasDriftSearch(this IServiceCollection services, IConfiguration config,
        string promptsDirectory, string aliasFile)
    {
        services.AddAtlasLocalSearch(config, promptsDirectory, aliasFile);
        services.AddAtlasGlobalSearch(config, promptsDirectory);
        services.AddOptions<DriftSearchOptions>()
            .Bind(config.GetSection("Atlas:Search:Drift"))
            .Validate(o => o.PrimerFolds > 0 && o.PrimerReports > 0 && o.Depth >= 0 && o.FollowUpsPerRound > 0
                           && o.MaxDegreeOfParallelism > 0 && o.TextUnitProp + o.CommunityProp <= 1,
                "Atlas:Search:Drift needs positive folds, reports, follow-ups and slots, and TextUnitProp + CommunityProp <= 1.");
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(_ => DriftPrimerPrompt.Load(promptsDirectory));
        services.TryAddSingleton(sp => DriftLocalPrompt.Load(promptsDirectory, sp.GetRequiredService<IOptions<AtlasOptions>>().Value.Search.AsOf));
        services.TryAddSingleton(_ => DriftReducePrompt.Load(promptsDirectory));
        services.TryAddSingleton<DriftReportLoader>();
        services.TryAddScoped<DriftTrace>();
        services.TryAddScoped<DriftPrimer>();
        services.TryAddScoped<DriftLocalStep>();
        services.TryAddScoped<DriftReduce>();
        services.TryAddScoped<DriftSearch>();
        return services;
    }
}
