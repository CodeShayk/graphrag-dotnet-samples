// Chapter 15 lab: the level planner, map-reduce over community reports, dynamic selection and root-cause counts.
//   dotnet run --project chapters/Chapter15-Global-Search -- plan --levels
//   dotnet run --project chapters/Chapter15-Global-Search -- ask --question q2 --level 1 [--dynamic] [--no-cache]
//   dotnet run --project chapters/Chapter15-Global-Search -- classify --type postmortem
//   dotnet run --project chapters/Chapter15-Global-Search -- counts --year 2025 --scope eng-all
using System.Reflection;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Global;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter15;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["plan"] = new HashSet<string> { "levels" },
    ["ask"] = new HashSet<string> { "question", "level", "dynamic", "no-cache" },
    ["classify"] = new HashSet<string> { "type" },
    ["counts"] = new HashSet<string> { "year", "scope" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, flags: new HashSet<string> { "levels", "dynamic", "no-cache" });
    if (parsed.Command == "plan" && !parsed.Flag("levels")) throw new LabUsageException("plan prints every level: run it as `plan --levels`.");
    if (parsed.Command == "ask") parsed.Required("question");
    if (parsed.Command == "classify") parsed.Required("type");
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

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
if (parsed.Command == "counts")
{
    try
    {
        return await GlobalLab.CountsAsync(parsed.IntOrDefault("year", 2025), parsed.Single("scope") ?? "eng-all", cts.Token);
    }
    catch (LabUsageException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
}

bool dynamic = parsed.Flag("dynamic"), noCache = parsed.Flag("no-cache");
int? level = parsed.Single("level") is null ? null : parsed.CountOrDefault("level", 1);

var builder = Host.CreateApplicationBuilder([]);
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);   // the Indexer's secrets id
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.ResolveIndexingPathsAgainstRepository();                               // the classifier's cache (Chapter 13)
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddAtlasGlobalSearch(builder.Configuration, LabPaths.PromptsDirectory);
builder.Services.PostConfigure<GlobalSearchOptions>(o =>
{
    // With --dynamic, --level sets Dynamic:MaxLevel; otherwise it sets the static cover's level.
    if (level is { } l && dynamic) o.Dynamic.MaxLevel = l;
    else if (level is { } s) o.Level = s;
});
if (noCache)
{
    // Timed runs: every answering call reaches Ollama (Chapter 6's uncached client under the "answering" key).
    builder.Services.AddAtlasUncachedChatClient("answering");
    builder.Services.AddKeyedSingleton<IChatClient>("answering", (sp, _) => sp.GetRequiredKeyedService<IChatClient>("answering-uncached"));
}

IHost host;
try
{
    host = builder.Build();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
using (host)
{
    var storage = host.Services.GetRequiredService<IOptions<StorageOptions>>();
    try
    {
        return parsed.Command switch
        {
            "plan" => await GlobalLab.PlanAsync(host.Services, cts.Token),
            "ask" => await GlobalLab.AskAsync(host.Services, parsed.Required("question"), dynamic, noCache, cts.Token),
            _ => await GlobalLab.ClassifyAsync(host.Services, parsed.Required("type"), cts.Token),
        };
    }
    catch (LabUsageException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
    catch (OptionsValidationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Console.Error.WriteLine("Set Atlas__Llm__<key>__Digest for extraction, answering and judge (Chapter 3) and the storage secrets from Chapter 9.");
        return 2;
    }
    catch (Exception ex) when (LabStorage.Explain(ex, storage.Value) is { } message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 15 lab: global search

    Reads the communities and reports Chapter 13 stored, on the backend in Atlas:Storage:Provider. ask needs Ollama with
    atlas-qwen3-16k, classify with atlas-qwen3-8k (Atlas__Llm__<key>__Digest set for all three keys); counts needs
    neither. Runs as an operator holding both scopes: reports blend restricted postmortems until Chapter 20.

    Commands:
      plan --levels
          For every level's cover (its communities plus coarser leaves with no children), the reports, their tiktoken
          total, the batch budget X = min(DataMaxTokens, floor((16384 - MapReserveTokens) / r) - P) and the map calls:
          lower bound ceil(sum / X) and packed batches after the seeded shuffle. Planned total = packed + 1 reduce.
      ask --question q2 --level N [--dynamic] [--no-cache]
          Map-reduce the level-N cover (or, with --dynamic, rate from the root down to MaxLevel N) and print the cited
          answer and the footer: planned and actual calls, rating calls, split batches, unread reports, dropped points
          by reason, points cut at the reduce, flagged reports read and the seed. --no-cache sends every call to Ollama.
          Atlas__Search__Global__ShuffleSeed and Atlas__Search__Global__MaxDegreeOfParallelism change the batching and
          the slots.
      classify --type postmortem
          Classify every postmortem's root cause with root-cause@v1 (certificates-and-credentials, retry-storms,
          configuration-drift, other; the quote must be in the root cause section), compare with
          tests/Contoso.Atlas.Tests/Labels/root-causes.json and write captures/root-causes.json.
      counts --year 2025 --scope eng-all
          Root-cause counts from that classification, for the postmortems of one year the scope can read (eng-all, or
          eng-all,fin-eng-restricted for an operator). Unclassified postmortems stay visible as "unclassified".
    """);
