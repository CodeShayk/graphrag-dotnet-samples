using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Evaluation;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Routing;
using QuestionType = Contoso.Atlas.Core.Evaluation.QuestionType;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter18;

/// <summary>Atlas:Evaluation (Chapter 18): the answering temperature the runner sends, the runs folder and the κ threshold.</summary>
public sealed class EvaluationOptions
{
    public float AnswerTemperature { get; set; } = 0.7f;
    public string RunsPath { get; set; } = "eval/runs";
    public string JudgeLabelsPath { get; set; } = "eval/judge-labels";

    /// <summary>Fixed before the run (an owner decision); null prints κ without withholding win rates.</summary>
    public double? KappaThreshold { get; set; }
}

/// <summary>The answer, judge and report commands (Listing 18.8).</summary>
public static class EvalLab
{
    /// <summary>local-unfused: local search with Atlas:Search:Hybrid:Enabled off (Chapter 14's ranking), to isolate fusion.</summary>
    public static readonly IReadOnlyList<string> KnownConfigs = ["vector", "local", "local-unfused", "global", "routed"];

    /// <summary>"vector,local,global,routed": each must be known, none repeated, and vector must be present to judge against.</summary>
    public static IReadOnlyList<string> ParseConfigs(string value)
    {
        var configs = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (configs.Count == 0) throw new LabUsageException("--configs needs at least one configuration.");
        if (configs.FirstOrDefault(c => !KnownConfigs.Contains(c)) is { } unknown)
            throw new LabUsageException($"Unknown configuration '{unknown}'. Use {string.Join(", ", KnownConfigs)}.");
        if (configs.Distinct().Count() != configs.Count) throw new LabUsageException("--configs names a configuration twice.");
        if (!configs.Contains("vector")) throw new LabUsageException("--configs must include vector: every judgment compares against the baseline.");
        return configs;
    }

    public static IReadOnlyList<long> ParseSeeds(string value)
    {
        var seeds = new List<long>();
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            seeds.Add(long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                ? s : throw new LabUsageException($"Seed '{part}' isn't a whole number."));
        if (seeds.Count == 0) throw new LabUsageException("--seeds needs at least one seed.");
        if (seeds.Distinct().Count() != seeds.Count) throw new LabUsageException("--seeds repeats a seed: three runs with one seed are one run counted three times.");
        return seeds;
    }

    /// <summary>"configs → mode": routed lets the router choose (null), the others force their mode.</summary>
    public static string? ModeFor(string config) => config switch
    {
        "routed" => null,
        "local-unfused" => "local",
        _ => config,
    };

    /// <summary>True for the configuration that answers with the hybrid legs switched off.</summary>
    public static bool Unfused(string config) => config == "local-unfused";

    /// <summary>Expected documents the current index holds no unit for: the harness fails loudly on any.</summary>
    public static IReadOnlyList<string> MissingEvidence(EvalQuestionSet set, IReadOnlyDictionary<string, int> unitsPerDocument) =>
        [.. set.Questions.SelectMany(q => q.Evidence.Select(e => (q.Id, e.DocumentId)).Concat(q.Edges.Select(e => (q.Id, e.DocumentId))))
            .Where(p => unitsPerDocument.GetValueOrDefault(p.DocumentId) == 0)
            .Select(p => $"{p.Id}: {p.DocumentId}").Distinct()];

    public static EvalRunStore Store(IServiceProvider services) =>
        new(LabPaths.Resolve(services.GetRequiredService<IOptions<EvaluationOptions>>().Value.RunsPath));

    // ---------------------------------------------------------------- answer

    public static async Task<int> AnswerAsync(IServiceProvider services, string questionsPath, IReadOnlyList<string> configs,
        IReadOnlyList<long> seeds, string? runId, CancellationToken ct)
    {
        var version = await LabAsk.EnsureOllamaAsync(services, ct);
        var evaluation = services.GetRequiredService<IOptions<EvaluationOptions>>().Value;
        var answering = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("answering");
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var baseline = services.GetRequiredService<Core.Baseline.BaselineIndex>();
        var set = EvalQuestionSet.Load(LabPaths.Resolve(questionsPath));
        var store = Store(services);

        // Expected evidence must resolve to units the current index holds (Chapter 21's v1.1 deletes WIKI-0311).
        var units = await new LabStore(services).ReadUnitsPerDocumentAsync(ct);
        if (MissingEvidence(set, units) is { Count: > 0 } missing)
            throw new LabUsageException($"Expected evidence has no text units in the current index ({set.Version}): {string.Join("; ", missing)}. " +
                                        "Edit the question file and bump its version; never compare results across versions.");

        runId ??= store.NextRunId();
        if (!EvalRunStore.IsRunId(runId)) throw new LabUsageException($"Run ids look like eval-r1, not '{runId}'.");
        EvalRunRecord record;
        if (store.Exists(runId))
        {
            record = store.ReadRecord(runId);
            if (record.QuestionsVersion != set.Version || !record.Configs.SequenceEqual(configs) || !record.Seeds.SequenceEqual(seeds))
                throw new LabUsageException($"{runId} was started with {record.QuestionsVersion}, configs {string.Join(",", record.Configs)} and seeds " +
                                            $"{string.Join(",", record.Seeds)}; resume it with the same options or start a new run.");
            Console.WriteLine($"Resuming {runId}: answers already recorded are skipped.");
        }
        else
        {
            record = new EvalRunRecord(runId, questionsPath, set.Version, configs, seeds, evaluation.AnswerTemperature,
                answering.Model, answering.Digest, Environment.MachineName, version, storage.Provider,
                Path.GetRelativePath(LabPaths.RepositoryRoot, baseline.CorpusDirectory), DateTimeOffset.Now);
            store.WriteRecord(record);
            var graph = services.GetRequiredService<IGraphStore>();
            foreach (var q in set.Questions)
                foreach (var edge in q.Edges)
                    store.Append(runId, EvalRunStore.Edges, await EdgeCheck.CheckAsync(graph, q.Id, edge, ct));
        }

        Console.WriteLine($"{runId}: {set.Version}, {set.Questions.Count} questions × {configs.Count} configurations × {seeds.Count} seeds = " +
                          $"{set.Questions.Count * configs.Count * seeds.Count} answer requests · answering temperature {evaluation.AnswerTemperature} · " +
                          $"{answering.Model} ({answering.Digest}) · Ollama {version} · {storage.Provider}");
        var done = store.Read<EvalAnswer>(runId, EvalRunStore.Answers).Select(a => (a.QuestionId, a.Config, a.Seed)).ToHashSet();
        var clock = Stopwatch.StartNew();
        foreach (var seed in seeds)
            foreach (var config in configs)
                foreach (var q in set.Questions)
                {
                    if (done.Contains((q.Id, config, seed))) continue;
                    await BeforeModelCallAsync(services, ct);
                    var answer = await AnswerOneAsync(services, q, config, seed, evaluation.AnswerTemperature, ct);
                    store.Append(runId, EvalRunStore.Answers, answer);
                    Console.WriteLine($"  seed {seed} · {config,-6} · {q.Id,-4} → {answer.Mode,-6} {(answer.Declined ? "declined" : answer.Refused ? "refused" : $"{answer.Words} words")}" +
                                      $"{(answer.Error is null ? "" : $" · error: {answer.Error}")} · {answer.Seconds:F1} s");
                }
        var (hits, misses) = services.GetRequiredService<CacheCounters>().For("answering");   // answering client's cache, this process
        var finished = store.ReadRecord(runId);
        store.WriteRecord(finished with
        {
            AnswersFinished = DateTimeOffset.Now,
            AnswerCacheHits = (finished.AnswerCacheHits ?? 0) + hits, AnswerCacheMisses = (finished.AnswerCacheMisses ?? 0) + misses,
        });
        Console.WriteLine($"Answering cache: {hits} hits, {misses} misses this session (runs 2 and 3 should all be misses).");
        Console.WriteLine($"Answered in {clock.Elapsed.TotalMinutes:F1} min. Unload the answering model before judging: " +
                          $"curl http://localhost:11434/api/generate -d '{{\"model\":\"{answering.Model}\",\"keep_alive\":0}}'");
        Console.WriteLine($"Next: dotnet run --project chapters/Chapter18-Evaluation -- judge --run {runId}");
        return 0;
    }

    /// <summary>Chapter 19: the harness waits on GpuSchedule.WaitForGpuAsync here (set by Program.cs); a no-op in tests.</summary>
    public static Func<IServiceProvider, CancellationToken, Task> BeforeModelCallAsync { get; set; } = (_, _) => Task.CompletedTask;

    public static async Task<EvalAnswer> AnswerOneAsync(IServiceProvider services, EvalQuestion q, string config, long seed,
        float temperature, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var scope = new AccessScope(q.Scopes.ToHashSet(StringComparer.Ordinal));
        try
        {
            await using var questionScope = services.CreateAsyncScope();
            using var unfused = Unfused(config) ? Core.Search.Hybrid.HybridRetriever.Suppress() : null;
            var r = await questionScope.ServiceProvider.GetRequiredService<AskService>()
                .AnswerAsync(new AskRequest(q.Text, seed, temperature), scope, ModeFor(config), ct);
            return new EvalAnswer(q.Id, config, seed, r.Route.Mode, r.Route.DecidedBy, r.Route.Reason, r.Answer, r.Refused, r.Declined,
                [.. r.Citations.Select(c => c.DocumentId).Distinct()], r.Evidence?.RankedDocuments ?? [], r.SearchedDocuments,
                r.Evidence?.SuppliedContext ?? "", r.Evidence?.Gated == false ? null : r.Gate, EvalAnswer.CountWords(r.Answer),
                r.InputTokens, r.ProbeSuspect, clock.Elapsed.TotalSeconds, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not LabUsageException)
        {
            return new EvalAnswer(q.Id, config, seed, ModeFor(config) ?? "routed", "", "", "", false, false, [], [], [], "", null, 0,
                null, false, clock.Elapsed.TotalSeconds, ex.Message);
        }
    }

    // ---------------------------------------------------------------- judge

    public static async Task<int> JudgeAsync(IServiceProvider services, string runId, CancellationToken ct)
    {
        var store = Store(services);
        if (!store.Exists(runId)) throw new LabUsageException($"No evaluation run '{runId}' under {store.Root}. Run the answer command first.");
        var version = await LabAsk.EnsureOllamaAsync(services, ct, key: "judge");
        var record = store.ReadRecord(runId);
        var judgeSettings = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("judge");
        var judgeOptions = services.GetRequiredService<IOptions<JudgeSettings>>().Value;
        var temperature = judgeOptions.Temperature;
        var prompt = services.GetRequiredService<JudgePrompt>();
        var set = EvalQuestionSet.Load(LabPaths.Resolve(record.QuestionsFile));
        var answers = store.Read<EvalAnswer>(runId, EvalRunStore.Answers);
        var judge = services.GetRequiredService<PairwiseJudge>();
        var groundedness = services.GetRequiredService<GroundednessScorer>();
        Console.WriteLine($"{runId}: judge {judgeSettings.Model} ({judgeSettings.Digest}), temperature {temperature}, {prompt.Version} · Ollama {version}. " +
                          "Keep `ollama show --license` for the judge with the run record.");
        if (judgeOptions.Licence.Length == 0)
            Console.WriteLine("Atlas:Evaluation:Judge:Licence is empty: paste `ollama show --license gemma3:12b` there so the run record keeps it.");
        store.WriteRecord(record with
        {
            JudgeModel = judgeSettings.Model, JudgeDigest = judgeSettings.Digest, JudgeTemperature = temperature, JudgePrompt = prompt.Version,
            JudgeLicence = judgeOptions.Licence.Length == 0 ? null : judgeOptions.Licence,
        });

        var byKey = answers.Where(a => a.Error is null).ToDictionary(a => (a.QuestionId, a.Config, a.Seed));
        var judged = set.Questions.Where(q => q.IsJudged).ToList();
        var doneJ = store.Read<EvalJudgment>(runId, EvalRunStore.Judgments).Select(j => (j.QuestionId, j.Config, j.Seed, j.Criterion)).ToHashSet();
        foreach (var seed in record.Seeds)
            foreach (var config in record.Configs.Where(c => c != "vector"))
                foreach (var q in judged)
                {
                    if (!byKey.TryGetValue((q.Id, config, seed), out var candidate) || !byKey.TryGetValue((q.Id, "vector", seed), out var baseline)) continue;
                    foreach (var c in Criterion.All)
                    {
                        if (doneJ.Contains((q.Id, config, seed, c.Name))) continue;
                        await BeforeModelCallAsync(services, ct);
                        var outcome = await judge.CompareAsync(q, c, candidate.Text, baseline.Text, seed, ct);
                        store.Append(runId, EvalRunStore.Judgments, new EvalJudgment(q.Id, config, seed, c.Name, outcome));
                        Console.WriteLine($"  seed {seed} · {config,-6} · {q.Id,-4} · {c.Name,-17} {outcome}");
                    }
                }

        var doneG = store.Read<EvalGroundedness>(runId, EvalRunStore.Groundedness).Select(g => (g.QuestionId, g.Config, g.Seed)).ToHashSet();
        foreach (var a in answers.Where(a => a.Error is null && !a.Declined && !a.Refused && a.SuppliedContext.Length > 0
                                           && judged.Any(q => q.Id == a.QuestionId) && !doneG.Contains((a.QuestionId, a.Config, a.Seed))))
        {
            await BeforeModelCallAsync(services, ct);
            var score = await groundedness.ScoreAsync(set.Questions.First(q => q.Id == a.QuestionId).Text, a.Text, a.SuppliedContext, ct);
            store.Append(runId, EvalRunStore.Groundedness, new EvalGroundedness(a.QuestionId, a.Config, a.Seed, score));
            Console.WriteLine($"  groundedness · {a.Config,-6} · {a.QuestionId,-4} · seed {a.Seed}: {(score is { } s ? s.ToString("F1", CultureInfo.InvariantCulture) : "no score")}");
        }

        if (store.Read<ReportGroundedness>(runId, EvalRunStore.Reports).Count == 0)
            await ScoreReportsAsync(services, store, runId, groundedness, ct);
        await AgreementAsync(services, store, runId, judge, groundedness, ct);
        store.WriteRecord(store.ReadRecord(runId) with { JudgeFinished = DateTimeOffset.Now });
        Console.WriteLine($"Next: dotnet run --project chapters/Chapter18-Evaluation -- report --run {runId}");
        return 0;
    }

    /// <summary>Each level-1 report, once per run, against the text units its findings cite (what it was written from).</summary>
    private static async Task ScoreReportsAsync(IServiceProvider services, EvalRunStore store, string runId, GroundednessScorer scorer, CancellationToken ct)
    {
        var graph = services.GetRequiredService<IGraphStore>();
        var set = await graph.GetCommunityReportsAsync(ct);
        foreach (var report in set.Reports.Where(r => r.Level == 1))
        {
            var units = await graph.GetTextUnitsAsync([.. report.Findings.SelectMany(f => f.TextUnitIds).Distinct()], ct);
            var context = string.Join("\n\n", units.Select(u => $"{u.DocumentId}\n{u.Text}"));
            var text = $"{report.Title}. {report.Summary} " + string.Join(" ", report.Findings.Select(f => $"{f.Summary} {f.Explanation}"));
            await BeforeModelCallAsync(services, ct);
            var score = await scorer.ScoreAsync($"Summarize community {report.CommunityId}.", text, context, ct);
            store.Append(runId, EvalRunStore.Reports, new ReportGroundedness(report.CommunityId, score));
            Console.WriteLine($"  report groundedness · {report.CommunityId}: {(score is { } s ? s.ToString("F1", CultureInfo.InvariantCulture) : "no score")}");
        }
    }

    public sealed record PairwiseLabel(string Question, string Criterion, string Answer1, string Answer2, string Label);
    public sealed record GroundednessLabel(string Question, string Answer, string Context, int Label);

    private static async Task AgreementAsync(IServiceProvider services, EvalRunStore store, string runId, PairwiseJudge judge,
        GroundednessScorer scorer, CancellationToken ct)
    {
        var folder = LabPaths.Resolve(services.GetRequiredService<IOptions<EvaluationOptions>>().Value.JudgeLabelsPath);
        var pairwise = ReadLabels<PairwiseLabel>(Path.Combine(folder, "pairwise.jsonl"));
        var grounded = ReadLabels<GroundednessLabel>(Path.Combine(folder, "groundedness.jsonl"));
        if (pairwise.Count == 0 && grounded.Count == 0)
        {
            Console.WriteLine($"No labelled judgments in {Path.GetRelativePath(LabPaths.RepositoryRoot, folder)}: the report prints κ as n/a.");
            return;
        }
        var verdicts = new List<(string, string)>();
        foreach (var l in pairwise)
        {
            var c = Criterion.All.FirstOrDefault(x => x.Name.Equals(l.Criterion, StringComparison.OrdinalIgnoreCase)) ?? Criterion.Comprehensiveness;
            var q = new EvalQuestion("label", QuestionType.Local, l.Question, [], [], [], [], []);
            verdicts.Add((l.Label, await judge.VerdictAsync(q, c, l.Answer1, l.Answer2, 42, ct) ?? "unparsed"));
        }
        var grades = new List<(int, int)>();
        foreach (var l in grounded)
            if (await scorer.ScoreAsync(l.Question, l.Answer, l.Context, ct) is { } s)
                grades.Add((l.Label, Math.Clamp((int)Math.Round(s), 1, 5)));
        var agreement = new JudgeAgreement(verdicts.Count == 0 ? null : Agreement.CohensKappa(verdicts), verdicts.Count,
            grades.Count == 0 ? null : Agreement.WeightedKappa(grades, 1, 5), grades.Count);
        store.WriteJson(runId, EvalRunStore.AgreementFile, agreement);
        Console.WriteLine($"Judge agreement: pairwise κ {agreement.PairwiseKappa:F2} on {verdicts.Count} labels; groundedness weighted κ {agreement.GroundednessKappa:F2} on {grades.Count}.");
    }

    private static List<T> ReadLabels<T>(string path) =>
        File.Exists(path)
            ? [.. File.ReadLines(path).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Select(l => JsonSerializer.Deserialize<T>(l, EvalQuestionSet.Json)!)]
            : [];

    // ---------------------------------------------------------------- report

    public static Task<int> ReportAsync(IServiceProvider services, string runId, CancellationToken ct)
    {
        var store = Store(services);
        if (!store.Exists(runId)) throw new LabUsageException($"No evaluation run '{runId}' under {store.Root}.");
        var record = store.ReadRecord(runId);
        var set = EvalQuestionSet.Load(LabPaths.Resolve(record.QuestionsFile));
        var evaluation = services.GetRequiredService<IOptions<EvaluationOptions>>().Value;
        var scoreCapture = Directory.Exists(LabPaths.ChapterCaptures("Chapter07-Extracting-Entities"))
            ? Directory.EnumerateFiles(LabPaths.ChapterCaptures("Chapter07-Extracting-Entities"), "score*").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        var report = EvalReportWriter.Write(record, set, store.Read<EvalAnswer>(runId, EvalRunStore.Answers),
            store.Read<EvalJudgment>(runId, EvalRunStore.Judgments), store.Read<EvalGroundedness>(runId, EvalRunStore.Groundedness),
            store.Read<EdgeCheckResult>(runId, EvalRunStore.Edges), store.Read<ReportGroundedness>(runId, EvalRunStore.Reports),
            store.ReadJson<JudgeAgreement>(runId, EvalRunStore.AgreementFile), evaluation.KappaThreshold,
            scoreCapture is null ? null : $"Chapter 7's score: {Path.GetRelativePath(LabPaths.RepositoryRoot, scoreCapture)}");
        var path = Path.Combine(LabPaths.CapturesDirectory, $"report-{runId}.md");
        File.WriteAllText(path, report);
        Console.WriteLine(report);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
        return Task.FromResult(0);
    }
}
