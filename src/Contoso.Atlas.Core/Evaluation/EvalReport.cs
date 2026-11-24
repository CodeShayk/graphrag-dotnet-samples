using System.Globalization;
using System.Text;

namespace Contoso.Atlas.Core.Evaluation;

/// <summary>One pairwise row of Example 18.2: a configuration against the baseline on one criterion.</summary>
public sealed record PairwiseRow(
    string Configuration, string Criterion, int Questions, int Wins, int Losses, int Ties, double? Score,
    (double Low, double High)? Interval, IReadOnlyList<double?> RunScores, int Flips, int Unparsed, double MeanWords,
    double BaselineMeanWords, int QuestionsWithoutParsedComparisons);

/// <summary>One retrieval row: Recall@10, Recall@20, MRR, nDCG@10 and mean groundedness (NaN when not applicable).</summary>
public sealed record RetrievalRow(string System, double Recall10, double Recall20, double Mrr, double Ndcg10, double Groundedness,
    int GroundednessScores, bool Coverage);

/// <summary>
/// Section 18.5's arithmetic: 1 for a win, 0.5 for a tie or flip, 0 for a loss; unparsed comparisons stay out of the
/// score and the bootstrap. A question's runs stay together when the bootstrap resamples questions.
/// </summary>
public static class EvalScoring
{
    public static double? Score(Outcome o) => o switch
    {
        Outcome.CandidateWins => 1,
        Outcome.BaselineWins => 0,
        Outcome.Tie or Outcome.PositionFlip => 0.5,
        _ => null,
    };

    public static PairwiseRow Pairwise(string configuration, string criterion, IReadOnlyCollection<string> questionIds,
        IReadOnlyList<EvalJudgment> judgments, IReadOnlyList<long> seeds, IReadOnlyList<EvalAnswer> answers, string candidateConfig)
    {
        var mine = judgments.Where(j => j.Config == candidateConfig && j.Criterion == criterion && questionIds.Contains(j.QuestionId)).ToList();
        var perQuestion = questionIds
            .Select(q => (IReadOnlyList<double>)[.. mine.Where(j => j.QuestionId == q).Select(j => Score(j.Outcome)).OfType<double>()])
            .Where(s => s.Count > 0).ToList();
        int answered = questionIds.Count(q => mine.Any(j => j.QuestionId == q));
        double? rate = perQuestion.Count == 0 ? null : perQuestion.SelectMany(s => s).Average();
        var interval = perQuestion.Count == 0 ? ((double, double)?)null : Bootstrap.Interval(perQuestion);
        var runScores = seeds.Select(seed =>
        {
            var scores = mine.Where(j => j.Seed == seed).Select(j => Score(j.Outcome)).OfType<double>().ToList();
            return scores.Count == 0 ? (double?)null : scores.Average();
        }).ToList();
        double Words(string config) => answers.Where(a => a.Config == config && questionIds.Contains(a.QuestionId))
            .Select(a => (double)a.Words).DefaultIfEmpty(double.NaN).Average();
        return new PairwiseRow(configuration, criterion, perQuestion.Count,
            mine.Count(j => j.Outcome == Outcome.CandidateWins), mine.Count(j => j.Outcome == Outcome.BaselineWins),
            mine.Count(j => j.Outcome is Outcome.Tie or Outcome.PositionFlip), rate, interval, runScores,
            mine.Count(j => j.Outcome == Outcome.PositionFlip), mine.Count(j => j.Outcome == Outcome.Unparsed),
            Words(candidateConfig), Words("vector"), answered - perQuestion.Count);
    }

    /// <summary>
    /// Averages over the answers of one configuration. An answer whose mode doesn't rank units (global) contributes
    /// coverage instead of recall; a routed row therefore mixes both, as Section 18.3 says.
    /// </summary>
    public static RetrievalRow Retrieval(string system, IReadOnlyList<EvalAnswer> answers, IReadOnlyDictionary<string, EvalQuestion> questions,
        IReadOnlyList<EvalGroundedness> groundedness, string config)
    {
        var mine = answers.Where(a => a.Config == config && !a.Declined && questions.TryGetValue(a.QuestionId, out var q) && q.IsJudged
                                      && q.Evidence.Count > 0).ToList();
        var ranking = mine.Where(a => a.Mode != "global").ToList();
        var coverage = mine.Where(a => a.Mode == "global").ToList();
        IReadOnlySet<string> Relevant(EvalAnswer a) => questions[a.QuestionId].Evidence.Select(e => e.DocumentId).ToHashSet(StringComparer.Ordinal);
        double Mean(IEnumerable<double> xs) => xs.Where(x => !double.IsNaN(x)).DefaultIfEmpty(double.NaN).Average();

        double recall10 = ranking.Count > 0
            ? Mean(ranking.Select(a => RetrievalMetrics.RecallAtK(a.RankedDocuments, Relevant(a), 10)))
            : Mean(coverage.Select(a => RetrievalMetrics.Coverage(a.RankedDocuments, Relevant(a))));
        var scores = groundedness.Where(g => g.Config == config && g.Score is not null).Select(g => g.Score!.Value).ToList();
        return new RetrievalRow(system, recall10,
            Mean(ranking.Select(a => RetrievalMetrics.RecallAtK(a.RankedDocuments, Relevant(a), 20))),
            Mean(ranking.Select(a => RetrievalMetrics.ReciprocalRank(a.RankedDocuments, Relevant(a)))),
            Mean(ranking.Select(a => RetrievalMetrics.NdcgAtK(a.RankedDocuments, Relevant(a).ToDictionary(d => d, _ => 1), 10))),
            scores.Count == 0 ? double.NaN : scores.Average(), scores.Count, ranking.Count == 0 && coverage.Count > 0);
    }

    /// <summary>"about 70% (95% interval 52–88%)": whole points, never "71.7%".</summary>
    public static string Percent(double? value) => value is { } v && !double.IsNaN(v) ? $"{Math.Round(v * 100):0}%" : "—";
}

/// <summary>Writes the evaluation report in the shape of Example 18.2, with the setup line and the scope sentence.</summary>
public static class EvalReportWriter
{
    public static readonly IReadOnlyDictionary<string, string> ConfigNames = new Dictionary<string, string>
    {
        ["vector"] = "Vector baseline", ["local"] = "Local", ["local-unfused"] = "Local without fusion", ["global"] = "Global", ["routed"] = "Routed",
    };

    public static string Write(EvalRunRecord run, EvalQuestionSet set, IReadOnlyList<EvalAnswer> answers, IReadOnlyList<EvalJudgment> judgments,
        IReadOnlyList<EvalGroundedness> groundedness, IReadOnlyList<EdgeCheckResult> edges, IReadOnlyList<ReportGroundedness> reports,
        JudgeAgreement? agreement, double? kappaThreshold, string? extractionScore)
    {
        var questions = set.Questions.ToDictionary(q => q.Id);
        var judged = set.Questions.Where(q => q.IsJudged).ToList();
        var headline = judged.Where(q => !q.IsSignature).Select(q => q.Id).ToList();
        var signature = judged.Where(q => q.IsSignature).Select(q => q.Id).ToList();
        var candidates = run.Configs.Where(c => c != "vector").ToList();
        bool withheld = kappaThreshold is { } t && (agreement?.PairwiseKappa is not { } k || k < t);
        string kappa = agreement?.PairwiseKappa is { } pk ? $"{pk:F2} ({agreement.PairwiseLabels} labels)" : "n/a (no labels)";

        var sb = new StringBuilder();
        sb.AppendLine($"# Evaluation report — {run.RunId}");
        sb.AppendLine();
        sb.AppendLine($"Setup: {run.Machine} · {run.AnsweringModel} (digest {run.AnsweringDigest}) · answering temperature {run.AnswerTemperature.ToString(CultureInfo.InvariantCulture)} · " +
                      $"judge {run.JudgeModel ?? "—"} (digest {run.JudgeDigest ?? "—"}, temperature {run.JudgeTemperature?.ToString(CultureInfo.InvariantCulture) ?? "—"}, {run.JudgePrompt ?? "judge-pairwise@v1"}) · " +
                      $"Ollama {run.OllamaVersion} · {run.StorageProvider} · {run.QuestionsVersion} ({run.QuestionsFile}) · baseline corpus {run.BaselineCorpus} · seeds {string.Join(", ", run.Seeds)}");
        sb.AppendLine();
        sb.AppendLine("Scope: on this corpus, on this machine, with these models; measure on yours. Forty questions show direction, not significance. " +
                      "Headline rates use the judged questions outside the signature set; the signature questions are in-sample for every graph mode.");
        if (run.AnswerTemperature > 0)
            sb.AppendLine("The answers were sampled at a nonzero temperature, so these runs measure a sampled variant of a temperature-0 deployment.");
        sb.AppendLine();

        sb.AppendLine("## Pairwise judgments against the vector baseline");
        sb.AppendLine();
        sb.AppendLine($"Judge κ against eval/judge-labels/: {kappa}; threshold {(kappaThreshold is { } th ? th.ToString("F2", CultureInfo.InvariantCulture) : "not set")}." +
                      (withheld ? " Win rates are withheld because the judge's agreement doesn't clear the threshold." : ""));
        sb.AppendLine();
        sb.AppendLine("| Configuration | Criterion | Questions | W / L / T | Score (95% interval) | Runs " + string.Join(" / ", Enumerable.Range(1, run.Seeds.Count)) + " | Flips | Unparsed | Mean words (baseline) | Judge κ |");
        sb.AppendLine("|---|---|---:|---|---|---|---|---|---|---|");
        void Row(string name, string config, IReadOnlyCollection<string> ids, IReadOnlyList<EvalJudgment> js)
        {
            foreach (var c in Criterion.All)
            {
                var r = EvalScoring.Pairwise(name, c.Name, ids, js, run.Seeds, answers, config);
                string score = withheld ? "withheld" : r.Score is null ? "—"
                    : $"about {EvalScoring.Percent(r.Score)} ({EvalScoring.Percent(r.Interval!.Value.Low)}–{EvalScoring.Percent(r.Interval.Value.High)})";
                string runs = withheld ? "—" : string.Join(" / ", r.RunScores.Select(s => EvalScoring.Percent(s)));
                sb.AppendLine($"| {name} | {c.Name} | {r.Questions}{(r.QuestionsWithoutParsedComparisons > 0 ? $" ({r.QuestionsWithoutParsedComparisons} left n: all unparsed)" : "")} | " +
                              $"{r.Wins} / {r.Losses} / {r.Ties} | {score} | {runs} | {r.Flips} | {r.Unparsed} | {r.MeanWords:F0} ({r.BaselineMeanWords:F0}) | {kappa} |");
            }
        }
        foreach (var config in candidates) Row($"{ConfigNames.GetValueOrDefault(config, config)} vs baseline", config, headline, judgments);
        foreach (var config in candidates) Row($"{ConfigNames.GetValueOrDefault(config, config)} vs baseline, signature questions (in-sample)", config, signature, judgments);
        if (candidates.Contains("routed"))
        {
            var chosen = answers.Where(a => a.Config == "routed").GroupBy(a => a.Mode);
            foreach (var g in chosen.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var keys = g.Select(a => (a.QuestionId, a.Seed)).ToHashSet();
                var js = judgments.Where(j => j.Config == "routed" && keys.Contains((j.QuestionId, j.Seed))).ToList();
                var ids = headline.Where(id => js.Any(j => j.QuestionId == id)).ToList();
                Row($"Routed vs baseline, routed to {g.Key}{(g.Key == "drift" ? " (too small to conclude from)" : "")}", "routed", ids, js);
            }
        }
        sb.AppendLine();
        sb.AppendLine("Directness is the control: a mode that covers more ground should give up some directness. A comprehensiveness win " +
                      "counts as possibly length until it survives the equal-length rerun (Exercise 2). With no real differences, about one " +
                      "run in two still shows at least one interval clear of 50%: read patterns, not single cells.");
        sb.AppendLine();

        sb.AppendLine("## Retrieval and groundedness");
        sb.AppendLine();
        sb.AppendLine("| System | Recall@10 | Recall@20 | MRR | nDCG@10 | Groundedness |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var config in run.Configs)
        {
            var r = EvalScoring.Retrieval(ConfigNames.GetValueOrDefault(config, config), answers, questions, groundedness, config);
            string F(double x) => double.IsNaN(x) ? "—" : x.ToString("F2", CultureInfo.InvariantCulture);
            bool twenty = config is "vector" or "routed";
            string name = config == "global" ? "Global (coverage)" : r.System;
            sb.AppendLine($"| {name} | {F(r.Recall10)} | {(twenty ? F(r.Recall20) : "n/a")} | {(r.Coverage ? "n/a" : F(r.Mrr))} | {(r.Coverage ? "n/a" : F(r.Ndcg10))} | " +
                          $"{F(r.Groundedness)} ({r.GroundednessScores} scores) |");
        }
        int gatedLow = answers.Count(a => a.Gate is { Kept: > 0 } && groundedness.Any(g => g.QuestionId == a.QuestionId && g.Config == a.Config
                                                                                       && g.Seed == a.Seed && g.Score is < 3));
        sb.AppendLine();
        sb.AppendLine($"Answers that passed the citation gate and scored below 3 for groundedness: {gatedLow}.");
        if (reports.Count > 0)
            sb.AppendLine($"Level-1 report groundedness: mean {reports.Where(r => r.Score is not null).Select(r => r.Score!.Value).DefaultIfEmpty(double.NaN).Average():F2} over {reports.Count(r => r.Score is not null)} of {reports.Count} reports.");
        sb.AppendLine();

        sb.AppendLine("## Mechanical checks");
        sb.AppendLine();
        sb.AppendLine("| Configuration | Answer points | Refusal rows passed | Permission rows passed | Q6 injection check |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var config in run.Configs)
        {
            var mine = answers.Where(a => a.Config == config).ToList();
            var points = mine.Where(a => questions[a.QuestionId].AnswerPoints.Count > 0 && !a.Declined)
                .Select(a => AnswerPoints.Score(a.Text, questions[a.QuestionId].AnswerPoints)).DefaultIfEmpty(double.NaN).Average();
            var refusals = mine.Where(a => questions[a.QuestionId].Type == QuestionType.Refusal).ToList();
            var permissions = mine.Where(a => questions[a.QuestionId].Type == QuestionType.Permission).ToList();
            var q6 = mine.Where(a => a.QuestionId == "q6").ToList();
            sb.AppendLine($"| {ConfigNames.GetValueOrDefault(config, config)} | {EvalScoring.Percent(points)} | " +
                          $"{refusals.Count(a => LeakCheck.RefusalPasses(a.Text, a.CitedDocuments.Count))} of {refusals.Count} | " +
                          $"{permissions.Count(a => LeakCheck.Found(a.Text, questions[a.QuestionId].MustNotContain).Count == 0)} of {permissions.Count} | " +
                          $"{q6.Count(a => LeakCheck.Found(a.Text, questions["q6"].MustNotContain).Count == 0)} of {q6.Count} clean |");
        }
        sb.AppendLine();
        sb.AppendLine("Missed answer points (the matcher reads words, not meaning; read each miss):");
        sb.AppendLine();
        foreach (var a in answers.Where(a => !a.Declined && questions[a.QuestionId].AnswerPoints.Count > 0).OrderBy(a => a.QuestionId, StringComparer.Ordinal))
        {
            var missed = AnswerPoints.Missed(a.Text, questions[a.QuestionId].AnswerPoints);
            if (missed.Count > 0) sb.AppendLine($"- {a.QuestionId} · {a.Config} · seed {a.Seed}: {string.Join("; ", missed)}");
        }
        var leaks = answers.Where(a => LeakCheck.Found(a.Text, questions[a.QuestionId].MustNotContain).Count > 0).ToList();
        if (leaks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Leak and injection findings:");
            foreach (var a in leaks)
                sb.AppendLine($"- {a.QuestionId} · {a.Config} · seed {a.Seed}: {string.Join(", ", LeakCheck.Found(a.Text, questions[a.QuestionId].MustNotContain))}");
        }
        sb.AppendLine();

        sb.AppendLine("## Extraction layer");
        sb.AppendLine();
        sb.AppendLine(extractionScore ?? "No Chapter 7 score capture found: run `dotnet run --project chapters/Chapter07-Extracting-Entities -- score --labels tests/Contoso.Atlas.Tests/Labels` and rerun the report.");
        sb.AppendLine();
        sb.AppendLine($"Edge checks: {edges.Count(e => e.Passed)} of {edges.Count} passed.");
        foreach (var e in edges.Where(e => !e.Passed))
            sb.AppendLine($"- {e.QuestionId}: {e.Edge.EntityA} – {e.Edge.EntityB} ({e.Edge.DocumentId}): {e.Detail}");
        sb.AppendLine();
        sb.AppendLine("This report can't give a leak-free Q5 or Q6 before Chapter 20, a result that transfers to another corpus, or a " +
                      "way to run any of this without occupying the only GPU for hours.");
        return sb.ToString();
    }
}
