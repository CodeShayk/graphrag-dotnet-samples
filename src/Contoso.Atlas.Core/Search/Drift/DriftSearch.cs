using System.Diagnostics;
using System.Numerics.Tensors;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Embeddings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Drift;

public sealed record FollowUp(string Text, int ParentScore, int Depth, string ParentId);

/// <summary>One DRIFT question's result: the primer answers, the follow-up answers, the reduced answer and the trace.</summary>
public sealed record DriftResult(string Question, IReadOnlyList<IntermediateAnswer> Primer, IReadOnlyList<IntermediateAnswer> FollowUps,
    DriftAnswer Answer, DriftTrace Trace);

/// <summary>
/// DRIFT search (Section 16.1): the primer, rounds of local search on the best unasked follow-ups up to Depth (each
/// round's answers propose the next round's questions), and a reduce that cites documents. Every call takes the
/// caller's token; the deadline is soft and checked between rounds.
/// </summary>
public sealed partial class DriftSearch(
    IEmbeddingGenerator<string, Embedding<float>> generator, EmbeddingInputs inputs, DriftPrimer primer,
    DriftLocalStep localStep, DriftReduce reduce, DriftTrace trace, TimeProvider time, IOptions<DriftSearchOptions> driftOptions)
{
    private DriftSearchOptions options => driftOptions.Value;

    private ParallelOptions Slots(CancellationToken ct) =>
        new() { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = ct };

    public async Task<DriftResult> AnswerAsync(string question, CancellationToken ct)
    {
        var (primed, followUps) = await GatherAsync(question, ct);
        var answer = await reduce.ReduceAsync(question, [.. primed, .. followUps], ct);
        return new DriftResult(question, primed, followUps, answer, trace);
    }

    /// <summary>Chapter 17: the primer and the follow-up rounds without the reduce.</summary>
    public async Task<(IReadOnlyList<IntermediateAnswer> Primer, IReadOnlyList<IntermediateAnswer> FollowUps)> GatherAsync(
        string question, CancellationToken ct)
    {
        var questionVector = await EmbedAsync(question, 0, ct);
        var primed = await primer.PrimeAsync(question, questionVector, ct);
        var followUps = await FollowUpRoundsAsync(question, questionVector, primed, ct);
        return (primed, followUps);
    }

    public DriftTrace Trace => trace;

    private async Task<List<IntermediateAnswer>> FollowUpRoundsAsync(
        string question, ReadOnlyMemory<float> questionVector,
        IReadOnlyList<IntermediateAnswer> primer, CancellationToken ct)
    {
        var results = new List<IntermediateAnswer>();
        var asked = new List<(string Text, ReadOnlyMemory<float> Vector)> { (question, questionVector) };
        var pending = primer
            .SelectMany(a => a.FollowUps.Select(q => new FollowUp(q, a.Score, 1, a.Id)))
            .ToList();
        var knownSoFar = KnownSoFar(primer, options.KnownSoFarWords);   // best primer answer, at most 150 words
        var deadline = time.GetUtcNow() + options.Deadline;

        for (var depth = 1; depth <= options.Depth; depth++)
        {
            if (time.GetUtcNow() > deadline) { trace.DeadlineReached(depth); break; }

            var round = new List<(FollowUp Question, ReadOnlyMemory<float> Vector)>();
            foreach (var f in pending.Where(p => p.Depth == depth)
                                     .OrderByDescending(p => p.ParentScore))
            {
                if (round.Count == options.FollowUpsPerRound) { trace.NotAsked(f); continue; }
                var v = await generator.GenerateVectorAsync(
                    inputs.ForQuery(f.Text), cancellationToken: ct);
                trace.Call(new DriftCall("embed", depth, null, null, 0, "ok"));
                if (IsRepeat(f.Text, v.Span, asked)) { trace.Repeat(f); continue; }
                asked.Add((f.Text, v));
                round.Add((f, v));
                trace.Asked(f);
            }
            if (round.Count == 0) break;

            var answers = new IntermediateAnswer?[round.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, round.Count), Slots(ct),
                async (i, token) => answers[i] = await localStep.AnswerAsync(
                    question, round[i].Question, round[i].Vector, knownSoFar, token));

            foreach (var a in answers.OfType<IntermediateAnswer>())
            {
                results.Add(a);
                pending.AddRange(a.FollowUps.Select(q => new FollowUp(q, a.Score, depth + 1, a.Id)));
            }
        }
        return results;
    }

    /// <summary>A repeat matches an earlier question's normalized text, or reaches RepeatSimilarity by cosine.</summary>
    public bool IsRepeat(string text, ReadOnlySpan<float> vector, IReadOnlyList<(string Text, ReadOnlyMemory<float> Vector)> asked)
    {
        var normalized = Normalize(text);
        foreach (var (earlier, v) in asked)
        {
            if (Normalize(earlier) == normalized) return true;
            if (TensorPrimitives.CosineSimilarity(vector, v.Span) >= options.RepeatSimilarity) return true;
        }
        return false;
    }

    /// <summary>The best-scored primer answer, cut to <paramref name="words"/> words, handles removed.</summary>
    public static string KnownSoFar(IReadOnlyList<IntermediateAnswer> primer, int words)
    {
        var best = primer.OrderByDescending(a => a.Score).FirstOrDefault();
        if (best is null) return "";
        var text = HandleText().Replace(best.Text, "");
        var split = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', split.Take(words));
    }

    public static string Normalize(string text) =>
        string.Join(' ', NonWord().Split(text.ToLowerInvariant()).Where(t => t.Length > 0));

    private async Task<ReadOnlyMemory<float>> EmbedAsync(string text, int depth, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var v = await generator.GenerateVectorAsync(inputs.ForQuery(text), cancellationToken: ct);
        trace.Call(new DriftCall("embed", depth, null, null, clock.Elapsed.TotalSeconds, "ok"));
        return v;
    }

    [GeneratedRegex(@"\[[FSRD]\d+\]")]
    private static partial Regex HandleText();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex NonWord();
}
