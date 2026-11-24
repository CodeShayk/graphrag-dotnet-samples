using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Evaluation;

/// <summary>One of the paper's four comparative criteria, with the definition the judge reads.</summary>
public sealed record Criterion(string Name, string Definition)
{
    public static Criterion Comprehensiveness { get; } = new("Comprehensiveness",
        "How much of what the question needs the answer covers.");
    public static Criterion Diversity { get; } = new("Diversity",
        "How many distinct perspectives and kinds of evidence the answer brings.");
    public static Criterion Empowerment { get; } = new("Empowerment",
        "How well the answer helps the reader understand the situation and make a judgment.");
    public static Criterion Directness { get; } = new("Directness",
        "How specifically and plainly the answer addresses the question asked.");

    public static IReadOnlyList<Criterion> All { get; } = [Comprehensiveness, Diversity, Empowerment, Directness];
}

/// <summary>Atlas:Evaluation:Judge: the judge's temperature, recorded in the run record and kept for Chapter 21's rerun.</summary>
public sealed class JudgeSettings
{
    public float Temperature { get; set; }

    /// <summary>Atlas:Evaluation:Judge:Licence: the judge model's licence text (ollama show --license), kept in the run record.</summary>
    public string Licence { get; set; } = "";
}

/// <summary>prompts/judge-pairwise@v1.txt (Listing 18.4): the question and both answers are data inside tags.</summary>
public sealed class JudgePrompt(string template)
{
    public const string FileName = "judge-pairwise@v1.txt";

    public string Template => template;

    public string Version { get; } = template.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    public static JudgePrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, FileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Render(string question, Criterion c, string answer1, string answer2) =>
        template.Replace("{{criterion_name}}", c.Name, StringComparison.Ordinal)
                .Replace("{{criterion_definition}}", c.Definition, StringComparison.Ordinal)
                .Replace("{{question}}", Neutralize(question), StringComparison.Ordinal)
                .Replace("{{answer_1}}", Neutralize(answer1), StringComparison.Ordinal)
                .Replace("{{answer_2}}", Neutralize(answer2), StringComparison.Ordinal);

    /// <summary>Copies of the question and answer tags inside data become [question], [/answer] and so on.</summary>
    public static string Neutralize(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"<(/?\s*(?:question|answer)\b[^>]*)>", m => "[" + m.Groups[1].Value + "]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}

public sealed record JudgeDraft(string Winner, string Reason);
public enum Outcome { CandidateWins, BaselineWins, Tie, PositionFlip, Unparsed }

/// <summary>
/// Listing 18.5: one question, one criterion, both slot orders with the run's seed; a win needs both orders to agree,
/// a verdict that only follows slot order is a position flip (scored as a tie), and an unparsed or truncated reply is
/// counted as Unparsed, never dropped.
/// </summary>
public sealed class PairwiseJudge(
    [FromKeyedServices("judge")] IChatClient judge,           // atlas-judge-16k: num_ctx 16384
    JudgePrompt prompt, IOptions<JudgeSettings> settings, ILogger<PairwiseJudge> log)
{
    // seed: the run's seed (42, 7 or 11) from the run record, used for both orders.
    public async Task<Outcome> CompareAsync(
        EvalQuestion q, Criterion c, string candidate, string baseline, long seed, CancellationToken ct)
    {
        var first  = await AskAsync(q, c, candidate, baseline, seed, ct);   // candidate in slot 1
        var second = await AskAsync(q, c, baseline, candidate, seed, ct);   // swapped
        if (first is null || second is null)
        {
            log.LogWarning("judge.unparsed {Question} {Criterion}", q.Id, c.Name);
            return Outcome.Unparsed;                                         // counted, never dropped
        }
        return (first, second) switch
        {
            ("1", "2") => Outcome.CandidateWins,
            ("2", "1") => Outcome.BaselineWins,
            ("1", "1") or ("2", "2") => Outcome.PositionFlip,               // scored as a tie
            _ => Outcome.Tie
        };
    }

    /// <summary>One order only, for agreement with the labelled verdicts in eval/judge-labels/: "1", "2", "tie" or null.</summary>
    public Task<string?> VerdictAsync(EvalQuestion q, Criterion c, string answer1, string answer2, long seed, CancellationToken ct) =>
        AskAsync(q, c, answer1, answer2, seed, ct);

    private async Task<string?> AskAsync(
        EvalQuestion q, Criterion c, string a1, string a2, long seed, CancellationToken ct)
    {
        var options = new ChatOptions { Seed = seed, Temperature = settings.Value.Temperature };
        ChatResponse<JudgeDraft> r = await judge.GetResponseAsync<JudgeDraft>(
            prompt.Render(q.Text, c, a1, a2), options, cancellationToken: ct);
        return r.TryGetResult(out var d) && d.Winner is "1" or "2" or "tie" ? d.Winner : null;
    }
}
