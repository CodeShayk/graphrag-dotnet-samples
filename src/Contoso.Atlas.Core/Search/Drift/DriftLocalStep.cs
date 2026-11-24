using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Local;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Drift;

/// <summary>prompts/drift-local@v1.txt (Example 16.1): local-answer@v1 plus the original question, known-so-far and a score.</summary>
public sealed class DriftLocalPrompt(string template, DateOnly asOf) : AnswerPrompt(template, asOf)
{
    public const string FileName = "drift-local@v1.txt";

    public static DriftLocalPrompt Load(string promptsDirectory, DateOnly asOf) => new(ReadFile(promptsDirectory, FileName), asOf);

    public static IReadOnlyDictionary<string, string> Extra(string originalQuestion, string knownSoFar) =>
        new Dictionary<string, string>
        {
            ["originalQuestion"] = originalQuestion.Trim(),
            ["knownSoFar"] = LocalContextBuilder.Neutralize(knownSoFar).Replace("</known>", "[/known]", StringComparison.OrdinalIgnoreCase)
                                                                       .Replace("<known>", "[known]", StringComparison.OrdinalIgnoreCase),
        };
}

public sealed record DriftLocalDraft(
    [property: Description("The answer, at most 150 words, citing R or S rows such as [S3]")] string Answer,
    [property: Description("0-100: how well the context answers the follow-up question")] int Score,
    [property: Description("At most three follow-up questions about what the context leaves open")] List<string> FollowUps);

/// <summary>
/// Chapter 14's pipeline for one follow-up, with three changes (Section 16.3): proportions 0.7 / 0.05, the drift-local
/// prompt with a score and follow-ups of its own, and a budget whose fixed part includes the original question and the
/// known-so-far summary. The truncation probe and one rebuild at three-quarters apply unchanged. Follow-ups are
/// model-written: they reach only this read-only path.
/// </summary>
public sealed partial class DriftLocalStep(
    SeedFinder seeds, LocalSearch local, LocalContextBuilder builder, DriftLocalPrompt prompt,
    [FromKeyedServices("answering")] IChatClient answering, TruncationProbe probe, TokenCounter tokens, DriftTrace trace,
    IOptions<DriftSearchOptions> driftOptions, IOptions<AtlasOptions> atlas)
{
    private const int LoadedContext = 16384;
    private int _answers;

    /// <summary>The local options with DRIFT's proportions.</summary>
    public LocalSearchOptions Options()
    {
        var l = atlas.Value.Search.Local;
        return new LocalSearchOptions
        {
            MaxTokens = l.MaxTokens, TextUnitProp = driftOptions.Value.TextUnitProp, CommunityProp = driftOptions.Value.CommunityProp,
            TopKEntities = l.TopKEntities, SimilarityPool = l.SimilarityPool, Hops = l.Hops, NextHopFrontier = l.NextHopFrontier,
            FetchPerEntity = l.FetchPerEntity, MaxRelationshipsPerEntity = l.MaxRelationshipsPerEntity, AnswerReserveTokens = l.AnswerReserveTokens,
        };
    }

    public int FixedTokens(string originalQuestion, string followUp, string knownSoFar) =>
        prompt.FixedTokens(tokens, followUp, DriftLocalPrompt.Extra(originalQuestion, knownSoFar));

    public async Task<IntermediateAnswer?> AnswerAsync(string originalQuestion, FollowUp followUp, ReadOnlyMemory<float> vector,
        string knownSoFar, CancellationToken ct)
    {
        var seedResult = await seeds.FindAsync(followUp.Text, vector, ct,
            scoped: AccessScope.Current is { } caller && !caller.Groups.Contains(AccessScopes.Restricted));   // Chapter 20
        var candidates = await local.GatherAsync(followUp.Text, seedResult, vector,
            AccessScope.Current?.Groups ?? AccessScopes.Operator, ct);   // the caller's scope from Chapter 20; fused from Chapter 17
        var extra = DriftLocalPrompt.Extra(originalQuestion, knownSoFar);
        var budget = LocalBudget.For(Options(), LoadedContext, atlas.Value.Search.TokenizerRatio,
            FixedTokens(originalQuestion, followUp.Text, knownSoFar));

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var context = builder.Build(candidates, attempt == 0 ? budget : budget.Scaled(0.75));
            var text = prompt.Fill(context.Text, followUp.Text, extra);
            var clock = Stopwatch.StartNew();
            var response = await answering.GetResponseAsync<DriftLocalDraft>([new ChatMessage(ChatRole.User, text)],
                new ChatOptions { MaxOutputTokens = atlas.Value.Search.Local.AnswerReserveTokens }, cancellationToken: ct);
            var verdict = probe.Check(tokens.Count(text), response.Usage?.InputTokenCount, LoadedContext);
            var outcome = verdict.Suspect ? $"suspect: {verdict.Reason}"
                : response.FinishReason == ChatFinishReason.Length || !response.TryGetResult(out var parsed) || parsed is null ? "length-or-unparseable"
                : "ok";
            trace.Call(new DriftCall("local", followUp.Depth, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount,
                clock.Elapsed.TotalSeconds, outcome));
            if (verdict.Suspect && attempt == 0) continue;                           // rebuild once at three-quarters
            if (outcome != "ok" || !response.TryGetResult(out var draft) || draft is null) return null;
            if (draft.Score is < 0 or > 100 || string.IsNullOrWhiteSpace(draft.Answer)) return null;

            var citations = new List<Citation>();
            var unsupplied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in Handle().Matches(draft.Answer).Select(m => m.Groups["h"].Value).Distinct())
            {
                var units = context.UnitsFor(h);
                if (units.Count == 0) { unsupplied.Add(h); continue; }
                citations.AddRange(units.Select(u => new Citation(h, u.DocumentId, u.SectionPaths, u.FirstPage, u.LastPage)));
            }
            var shown = Handle().Replace(draft.Answer, m => unsupplied.Contains(m.Groups["h"].Value) ? "[unsupported]" : m.Value);
            var id = $"local:{followUp.Depth}.{Interlocked.Increment(ref _answers)}";
            return new IntermediateAnswer(id, "local", followUp.Depth, followUp.Text, shown.Trim(), draft.Score,
                [.. (draft.FollowUps ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).Take(3)], citations);
        }
        return null;
    }

    [GeneratedRegex(@"\[(?<h>[SR]\d+)\]")]
    private static partial Regex Handle();
}
