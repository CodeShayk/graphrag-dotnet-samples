// Chapter 18 lab: the evaluation harness (Listing 18.8).
//   dotnet run --project chapters/Chapter18-Evaluation -- answer --questions eval/questions@v1.json --configs "vector,local,global,routed" --seeds "42,7,11"
//   dotnet run --project chapters/Chapter18-Evaluation -- judge --run eval-r1
//   dotnet run --project chapters/Chapter18-Evaluation -- report --run eval-r1
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Evaluation;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter18;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["answer"] = new HashSet<string> { "questions", "configs", "seeds", "run" },
    ["judge"] = new HashSet<string> { "run" },
    ["report"] = new HashSet<string> { "run" },
};

LabArgs parsed;
IReadOnlyList<string> configs = [];
IReadOnlyList<long> seeds = [];
try
{
    parsed = LabArgs.Parse(args, commands);
    if (parsed.Command == "answer")
    {
        parsed.Required("questions");
        configs = EvalLab.ParseConfigs(parsed.Single("configs") ?? "vector,local,global,routed");
        seeds = EvalLab.ParseSeeds(parsed.Single("seeds") ?? "42,7,11");
    }
    else if (parsed.Command is "judge" or "report") parsed.Required("run");
}
catch (LabUsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    PrintHelp();
    return 2;
}
if (parsed.HelpRequested || parsed.Command is null)
{
    PrintHelp();
    return 0;
}

var builder = LabAsk.CreateBuilder();
builder.Services.AddOptions<EvaluationOptions>().Bind(builder.Configuration.GetSection("Atlas:Evaluation"));
builder.Services.AddOptions<JudgeSettings>().Bind(builder.Configuration.GetSection("Atlas:Evaluation:Judge"));
builder.Services.AddSingleton(_ => JudgePrompt.Load(LabPaths.PromptsDirectory));
// Every judge call, the ones GroundednessEvaluator makes included, goes through Chapter 3's truncation probe.
builder.Services.AddSingleton(sp => new ProbingChatClient(sp.GetRequiredKeyedService<IChatClient>("judge"),
    sp.GetRequiredService<TruncationProbe>(), sp.GetRequiredService<TokenCounter>(),
    sp.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("judge").NumCtx,
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Atlas.Judge")));
builder.Services.AddSingleton(sp => new PairwiseJudge(sp.GetRequiredService<ProbingChatClient>(), sp.GetRequiredService<JudgePrompt>(),
    sp.GetRequiredService<IOptions<JudgeSettings>>(), sp.GetRequiredService<ILogger<PairwiseJudge>>()));
builder.Services.AddSingleton(sp => new GroundednessScorer(sp.GetRequiredService<ProbingChatClient>()));
// Chapter 19: evaluation runs are batch work: they wait for the batch window and for questions to go quiet.
builder.Services.AddAtlasIndexRunStore(builder.Configuration, LabPaths.PromptsDirectory);
builder.Services.AddAtlasGpuSchedule(builder.Configuration);
EvalLab.BeforeModelCallAsync = (services, ct) => services.GetRequiredService<GpuSchedule>().WaitForGpuAsync(ct);

return await LabAsk.RunAsync(builder, (services, ct) => parsed.Command switch
{
    "answer" => EvalLab.AnswerAsync(services, parsed.Required("questions"), configs, seeds, parsed.Single("run"), ct),
    "judge" => EvalLab.JudgeAsync(services, parsed.Required("run"), ct),
    "report" => EvalLab.ReportAsync(services, parsed.Required("run"), ct),
    _ => Task.FromResult(2),
});

static void PrintHelp() => Console.WriteLine("""
    Chapter 18 lab: evaluating GraphRAG against the baseline

    Needs Chapter 13's index (Neo4j or PostgreSQL), Ollama with atlas-qwen3-16k and nomic-embed-text for answer, and
    atlas-judge-16k (FROM gemma3:12b, modelfiles/atlas-judge-16k.Modelfile) for judge; every digest set. Runs live under
    Atlas:Evaluation:RunsPath (eval/runs/<run>, git-ignored: answers quote restricted documents).

    Commands:
      answer --questions eval/questions@v1.json --configs "vector,local,global,routed" --seeds "42,7,11" [--run eval-rN]
          Fails loudly if an expected document has no text unit in the current index. Records the edge checks, then asks
          every question in every configuration with every seed (vector, local and global through POST /api/ask/{mode},
          routed through POST /api/ask, in process), sending the seed and Atlas:Evaluation:AnswerTemperature in the ask
          request. Permission questions are asked as eng-all, the rest as an operator. Without --run it starts the next
          eval-rN; with an existing run it resumes, skipping recorded answers.
      judge --run eval-rN
          Pairwise judgments against the vector baseline on the judged questions, four criteria, both slot orders, with
          each run's seed (judge-pairwise@v1); groundedness for every answer against its supplied context and for each
          level-1 report; κ against eval/judge-labels/ when labels exist. Resumes where it stopped.
      report --run eval-rN
          Writes captures/report-eval-rN.md: pairwise rows with W / L / T, bootstrap intervals, per-run rates, flips,
          unparsed counts and mean words; retrieval metrics; mechanical checks; edge checks.
    """);
