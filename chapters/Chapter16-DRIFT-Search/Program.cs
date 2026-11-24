// Chapter 16 lab: DRIFT search with its trace and the depth lab.
//   dotnet run --project chapters/Chapter16-DRIFT-Search -- ask --question q7 --depth 1
// Listing 16.4 repeats it for depths 1 to 3 and seeds 42, 7 and 11 through Atlas__Llm__answering__Seed; answering
// calls use the in-memory cache, so every run starts cold.
using System.Reflection;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Drift;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter16;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["ask"] = new HashSet<string> { "question", "depth" },
};

LabArgs parsed;
int? depth;
try
{
    parsed = LabArgs.Parse(args, commands);
    if (parsed.Command == "ask") parsed.Required("question");
    depth = parsed.Single("depth") is null ? null : parsed.CountOrDefault("depth", 1);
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

var builder = Host.CreateApplicationBuilder([]);
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);   // the Indexer's secrets id
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.ResolveIndexingPathsAgainstRepository();
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddAtlasEmbeddings(builder.Configuration);
builder.Services.AddAtlasDriftSearch(builder.Configuration, LabPaths.PromptsDirectory, Path.Combine(LabPaths.Corpus(null), "aliases.json"));
builder.Services.PostConfigure<DriftSearchOptions>(o => { if (depth is { } d) o.Depth = d; });   // --depth overrides Atlas:Search:Drift:Depth

IHost host;
try
{
    host = builder.Build();
    host.Services.GetService<IStartupValidator>()?.Validate();
}
catch (Exception ex) when (ex is InvalidOperationException or OptionsValidationException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
using (host)
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    var storage = host.Services.GetRequiredService<IOptions<StorageOptions>>();
    try
    {
        return await DriftLab.AskAsync(host.Services, parsed.Required("question"), cts.Token);
    }
    catch (LabUsageException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
    catch (OptionsValidationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Console.Error.WriteLine("Set Atlas__Llm__<key>__Digest for extraction, answering and judge (Chapter 3), " +
                                "Atlas__Embedding__Digest (Chapter 10) and the storage secrets from Chapter 9.");
        return 2;
    }
    catch (Exception ex) when (LabStorage.Explain(ex, storage.Value) is { } message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 16 lab: DRIFT search

    Reads the index Chapter 13 built (report vectors, entities, relationships, text units). Needs Ollama with
    atlas-qwen3-16k and nomic-embed-text (digests set). Runs as an operator: the primer reads reports whole.

    Commands:
      ask --question q7|"free text" [--depth N]
          Embed the question, read the PrimerReports nearest reports in PrimerFolds calls (round-robin by rank), run
          rounds of local search (proportions 0.7 / 0.05, drift-local@v1) on the FollowUpsPerRound best unasked
          follow-ups up to the depth, dropping repeats by text or cosine, and reduce the answers into one answer citing
          documents (drift-reduce@v1). Prints the primer answers, every follow-up with what happened to it, the answer,
          its documents, the calls by kind against Table 16.2's envelope, tokens and wall-clock time, and for q7 whether
          DOC-ADR-0051 and DOC-PM-2025-021 are cited and whether the text names ADR-0051. --depth overrides
          Atlas:Search:Drift:Depth; Atlas__Llm__answering__Seed sets the answering seed. Writes
          captures/ask-<id>-depth<N>-seed<S>.json.
    """);
