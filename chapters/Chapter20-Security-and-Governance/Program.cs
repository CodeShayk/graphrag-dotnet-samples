// Chapter 20 lab: Q5 under two scopes, the canary scan, Q6, and the review gate (Listing 20.7).
//   dotnet run --project chapters/Chapter20-Security-and-Governance -- gate --run atlas-index-r3 --previous atlas-index-r1
//   dotnet run --project chapters/Chapter20-Security-and-Governance -- ask --question q5 --as samir
//   dotnet run --project chapters/Chapter20-Security-and-Governance -- scan --all-levels --include-variants
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter20;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["gate"] = new HashSet<string> { "run", "previous" },
    ["ask"] = new HashSet<string> { "question", "as", "show-artifacts" },
    ["scan"] = new HashSet<string> { "all-levels", "include-variants", "include-files" },
    ["replay-erasures"] = new HashSet<string>(),
};
var flags = new HashSet<string> { "show-artifacts", "all-levels", "include-variants", "include-files" };

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, flags);
    switch (parsed.Command)
    {
        case "gate": parsed.Required("run"); parsed.Required("previous"); break;
        case "ask": parsed.Required("question"); LabUsers.Resolve(parsed.Required("as")); break;
    }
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
builder.Services.AddAtlasIndexRunStore(builder.Configuration, LabPaths.PromptsDirectory);
builder.Services.AddSingleton<PublishStep>();
builder.Services.AddSingleton<ErasureLog>();
// Listings 20.3 and 20.4: what still points at a logged erasure, on the selected backend.
if (builder.Configuration["Atlas:Storage:Provider"] == "PostgreSql")
    builder.Services.AddSingleton<Contoso.Atlas.Core.Security.IErasureCheck, Contoso.Atlas.Core.Security.PostgresErasureCheck>();
else
    builder.Services.AddSingleton<Contoso.Atlas.Core.Security.IErasureCheck, Contoso.Atlas.Core.Security.Neo4jErasureCheck>();
builder.Services.AddSingleton(sp => new FileStageOutputStore(sp.GetRequiredService<IOptions<IndexingOptions>>().Value.OutputsPath));
// The gate reads the run's own store (its PostgreSQL database or Neo4j container); the other commands read the
// published run's store when one is published.
var target = parsed.Command == "gate" ? parsed.Required("run") : PublishedRunId();
if (target is not null)
    builder.Services.PostConfigure<StorageOptions>(o => RunStoreTargets.Apply(o, builder.Configuration, target));

return await LabAsk.RunAsync(builder, (services, ct) => parsed.Command switch
{
    "gate" => SecurityLab.GateAsync(services, parsed.Required("run"), parsed.Required("previous"), ct),
    "ask" => SecurityLab.AskAsync(services, parsed.Required("question"), parsed.Required("as"), parsed.Flag("show-artifacts"), ct),
    "scan" => SecurityLab.ScanAsync(services, parsed.Flag("all-levels"), parsed.Flag("include-variants"), parsed.Flag("include-files"), ct),
    "replay-erasures" => SecurityLab.ReplayErasuresAsync(services, ct),
    _ => Task.FromResult(2),
});

static string? PublishedRunId()
{
    var file = LabPaths.Resolve("index/runs/published.json");
    return File.Exists(file)
        ? System.Text.Json.JsonSerializer.Deserialize<PublishedRun>(File.ReadAllText(file), FileStageOutputStore.Json)?.RunId
        : null;
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 20 lab: security, privacy and governance

    Reads the index built with this chapter's changes (atlas-index-r3: hidden blocks stripped, quarantine, PERSON
    policy, relationship access groups and scoped variants). ask and gate need Ollama with atlas-qwen3-16k and
    nomic-embed-text (digests set). Test users: samir (eng-all), priya, tomas and leah (eng-all and fin-eng-restricted).

    Commands:
      gate --run atlas-index-r3 --previous atlas-index-r1
          The review gate on the run's own store: a canary scan over every description, relationship description and
          report (scoped variants included); a membership diff against the previous run; the refusal and permission
          rows of eval/questions@v1.json, Q5 as eng-all and Q6; the run record (no cloud tag, Ollama only, digests
          unchanged unless Chapter20:DigestChangeIntended, quarantine reviewed). Passing publishes the run
          (index/runs/published.json); failing leaves the previous run serving.
      ask --question q5|q6|"free text" --as samir|priya|tomas|leah [--show-artifacts]
          Ask as a test user: the route, the answer or decline, sources, searched documents, the gate counters, and
          the canary scan of the answer. --show-artifacts prints CarrierPortal's and Northwind Telematics' descriptions
          and the reports above them, as that user sees them, and scans them for Northwind near onboarding.
      scan [--all-levels] [--include-variants] [--include-files]
          The canary scan over descriptions, relationship descriptions and reports (level 0 unless --all-levels;
          scoped variants with --include-variants). --include-files also scans the response cache and stage outputs,
          where a hit means an old reply survived eviction.
      replay-erasures
          After restoring a backup: replays index/erasure-log.jsonl against the store (the published run's), deleting
          every logged document the restore brought back, then counts what still points at each logged document
          (Listings 20.3 and 20.4). Run an update afterwards to re-derive what the restored documents fed.
    """);
