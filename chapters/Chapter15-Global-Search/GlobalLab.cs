using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Search.Global;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter15;

/// <summary>One level's line in `plan --levels` (Example 15.1).</summary>
public sealed record LevelPlan(int Level, int Reports, int ReportTokens, int BatchBudget, int LowerBound, int Packed, int Leaves);

/// <summary>The root-cause labels file in tests/Contoso.Atlas.Tests/Labels/.</summary>
public sealed record RootCauseLabels(string Description, IReadOnlyList<string> Categories, IReadOnlyDictionary<string, string> Labels)
{
    public const string RelativePath = "tests/Contoso.Atlas.Tests/Labels/root-causes.json";

    public static RootCauseLabels Load(string path) =>
        JsonSerializer.Deserialize<RootCauseLabels>(File.ReadAllText(path), LabCorpus.Json)
        ?? throw new LabUsageException($"'{path}' holds no labels.");
}

/// <summary>The plan, ask, classify and counts commands.</summary>
public static class GlobalLab
{
    public static string ClassificationPath => Path.Combine(LabPaths.CapturesDirectory, "root-causes.json");

    /// <summary>The map-call count every level's cover would cost, before a single call is made.</summary>
    public static IReadOnlyList<LevelPlan> PlanLevels(CommunityTree tree, GlobalPrompts prompts, GlobalSearchOptions o, double ratio, string question)
    {
        int budget = MapPlanner.BatchBudget(o, MapStep.LoadedContext, ratio, prompts.MapFixedTokens(question));
        return [.. tree.Levels.Select(level =>
        {
            var cover = tree.Cover(level);
            var rendered = cover.Select(r => prompts.Measure(r.Report)).ToList();
            var plan = MapPlanner.Plan(rendered, budget, o.ShuffleSeed);
            return new LevelPlan(level, rendered.Count, rendered.Sum(r => r.Tokens), budget, plan.LowerBound, plan.Batches.Count,
                cover.Count(r => r.Level < level));
        })];
    }

    // ---------------------------------------------------------------- plan --levels

    public static async Task<int> PlanAsync(IServiceProvider services, CancellationToken ct)
    {
        var o = services.GetRequiredService<IOptions<GlobalSearchOptions>>().Value;
        var ratio = services.GetRequiredService<IOptions<AtlasOptions>>().Value.Search.TokenizerRatio;
        var tree = new CommunityTree(await services.GetRequiredService<IGraphStore>().GetCommunityReportsAsync(ct));
        if (tree.Communities == 0) throw new LabUsageException("The store holds no communities: run Chapter 13's index first.");
        var question = LabQuestions.Resolve("q2").Question;
        var levels = PlanLevels(tree, services.GetRequiredService<GlobalPrompts>(), o, ratio, question);

        Console.WriteLine($"{"level",-6} {"reports",8} {"report tokens",14} {"batch budget",13}  map calls (lower bound / packed)");
        foreach (var l in levels)
            Console.WriteLine($"{l.Level + (l.Level == o.Level ? "*" : ""),-6} {l.Reports,8} {l.ReportTokens,14:N0} {l.BatchBudget,13:N0}  {l.LowerBound} / {l.Packed}" +
                              (l.Leaves > 0 ? $"   ({l.Leaves} coarser leaves carried up)" : ""));
        Console.WriteLine($"* Atlas:Search:Global:Level · cover: the level's communities plus coarser leaves with no children");
        Console.WriteLine($"shuffle seed {o.ShuffleSeed} · planned total = packed + 1 reduce · r {ratio}, P counted for Q2 with tiktoken");
        await File.WriteAllTextAsync(Path.Combine(LabPaths.CapturesDirectory, "plan-levels.json"),
            JsonSerializer.Serialize(new { o.ShuffleSeed, ratio, levels }, LabCorpus.Json), ct);
        return 0;
    }

    // ---------------------------------------------------------------- ask

    public static async Task<int> AskAsync(IServiceProvider services, string questionArg, bool dynamic, bool noCache, CancellationToken ct)
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var answering = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("answering");   // validates
        var o = services.GetRequiredService<IOptions<GlobalSearchOptions>>().Value;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(answering.Model, ct);
        }
        var (id, question) = LabQuestions.Resolve(questionArg);
        var setup = $"{Environment.MachineName} · {answering.Model} (digest {answering.Digest}) · num_ctx {answering.NumCtx} · " +
                    $"level {(dynamic ? $"dynamic to {o.Dynamic.MaxLevel} (threshold {o.Dynamic.Threshold})" : o.Level.ToString())} · " +
                    $"seed {o.ShuffleSeed} · MaxDegreeOfParallelism {o.MaxDegreeOfParallelism} · {(noCache ? "no cache" : "in-memory cache")} · " +
                    $"operator scope · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine($"{id}: {question}");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await services.GetRequiredService<GlobalSearch>().AnswerAsync(question, dynamic, ct);
        var seconds = clock.Elapsed.TotalSeconds;

        Console.WriteLine($"Plan: {result.Footer.ReportsInCover} reports, batch budget {result.Footer.BatchBudget}, " +
                          $"lower bound {result.Plan.LowerBound}, packed {result.Plan.Batches.Count}, planned calls {result.Plan.PlannedCalls}");
        Console.WriteLine();
        Console.WriteLine(result.Answer.Text);
        Console.WriteLine();
        Console.WriteLine("Sources: " + (result.Answer.Citations.Count == 0 ? "none"
            : string.Join(", ", result.Answer.Citations.Select(c => c.ToString()).Distinct())));
        var years = result.Answer.Citations.Select(c => c.DocumentId).Where(d => d.StartsWith("DOC-PM-", StringComparison.Ordinal)).Distinct().ToList();
        if (years.Count > 0 && years.All(d => !d.StartsWith("DOC-PM-2025-", StringComparison.Ordinal)))
            Console.WriteLine("Every postmortem cited is from before 2025: the answer has drifted out of the question's scope.");
        Console.WriteLine(result.Footer);
        Console.WriteLine($"Wall-clock: {seconds:F1} s (calls from the cache take no GPU time; use --no-cache for timings)");

        var capture = Path.Combine(LabPaths.CapturesDirectory,
            $"ask-{id.ToLowerInvariant()}-level{(dynamic ? $"{o.Dynamic.MaxLevel}-dynamic" : o.Level.ToString())}-seed{o.ShuffleSeed}{(noCache ? "-nocache" : "")}.json");
        await File.WriteAllTextAsync(capture, JsonSerializer.Serialize(new
        {
            setup, id, question, seconds, plan = new { result.Plan.LowerBound, packed = result.Plan.Batches.Count, result.Plan.Seed },
            answer = result.Answer.Text, citations = result.Answer.Citations, footer = result.Footer,
            batches = result.Batches.Select(b => new
            {
                b.Batch.Index, reports = b.Batch.Reports.Select(r => r.CommunityId), b.Failure,
                points = b.Points.Select(p => new { p.Score, p.Description, findings = p.Findings.Select(f => f.ToString()) }),
            }),
        }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Rel(capture)}");
        return 0;
    }

    // ---------------------------------------------------------------- classify --type postmortem

    public static async Task<int> ClassifyAsync(IServiceProvider services, string type, CancellationToken ct)
    {
        if (type != "postmortem") throw new LabUsageException($"classify knows only --type postmortem, not '{type}'.");
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var extraction = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction");   // validates
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(extraction.Model, ct);
        }
        var run = await new CorpusParser().ParseAsync(LabPaths.Corpus(null), ct);
        var postmortems = run.Distinct.Where(d => d.Id.StartsWith("DOC-PM-", StringComparison.Ordinal)).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var classifier = services.GetRequiredService<RootCauseClassifier>();
        Console.WriteLine($"Classifying {postmortems.Count} postmortems with root-cause@v1 on {extraction.Model} into: " +
                          string.Join(", ", RootCauseClassifier.Categories));

        var results = new List<RootCauseResult>();
        foreach (var pm in postmortems)
            results.Add(await classifier.ClassifyAsync(pm, ct));       // cached like any other extraction-client call

        var labels = RootCauseLabels.Load(LabPaths.Resolve(RootCauseLabels.RelativePath));
        int agree = 0;
        foreach (var r in results)
        {
            var corpusId = r.DocumentId["DOC-".Length..];
            var expected = labels.Labels.GetValueOrDefault(corpusId, "?");
            agree += expected == r.Category ? 1 : 0;
            Console.WriteLine($"  {corpusId,-12} {r.Category,-30} {(expected == r.Category ? "" : $"label: {expected}")}{(r.Failure is null ? "" : $" ({r.Failure})")}");
        }
        Console.WriteLine($"{agree} of {results.Count} agree with {RootCauseLabels.RelativePath}; " +
                          $"{results.Count(r => r.Category == RootCauseClassifier.Unclassified)} unclassified.");
        await File.WriteAllTextAsync(ClassificationPath, JsonSerializer.Serialize(new { model = extraction.Model, extraction.Digest, results }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Rel(ClassificationPath)}");
        return 0;
    }

    // ---------------------------------------------------------------- counts --year 2025 --scope eng-all

    public static async Task<int> CountsAsync(int year, string scope, CancellationToken ct)
    {
        if (!File.Exists(ClassificationPath))
            throw new LabUsageException($"'{Rel(ClassificationPath)}' doesn't exist. Run `classify --type postmortem` first.");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(ClassificationPath, ct));
        var categories = json.RootElement.GetProperty("results").EnumerateArray()
            .ToDictionary(r => r.GetProperty("documentId").GetString()!, r => r.GetProperty("category").GetString()!);
        var run = await new CorpusParser().ParseAsync(LabPaths.Corpus(null), ct);
        var documents = run.Distinct.Select(d => categories.TryGetValue(d.Id, out var c) && c != RootCauseClassifier.Unclassified
            ? PostmortemCounts.WithRootCause(d, c) : d).ToList();
        var access = AccessScopes.Parse(scope);

        var counts = PostmortemCounts.RootCauseCounts(documents, year, access);
        Console.WriteLine($"Root causes of {year} postmortems visible to {string.Join(" + ", access.Order(StringComparer.Ordinal))} " +
                          $"(from {Rel(ClassificationPath)}; atlas-corpus-v1.0 sample):");
        foreach (var category in RootCauseClassifier.Categories.Append(RootCauseClassifier.Unclassified))
            if (counts.TryGetValue(category, out var n)) Console.WriteLine($"  {category,-30} {n}");
        Console.WriteLine($"  {"total",-30} {counts.Values.Sum()}");
        return 0;
    }

    private static string Rel(string path) => Path.GetRelativePath(LabPaths.RepositoryRoot, path);
}
