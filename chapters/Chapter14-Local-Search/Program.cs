// Chapter 14 lab: local search, seeds to a budgeted context to a cited answer, beside the Chapter 2 baseline.
//   dotnet run --project chapters/Chapter14-Local-Search -- ask --question q1 --compare-baseline
//   dotnet run --project chapters/Chapter14-Local-Search -- ask --question q1 --top-k-entities 5 --hub-cap 3
//   dotnet run --project chapters/Chapter14-Local-Search -- ask --question "Which carrier did Contoso sign after 2026-03-02?"
using System.Reflection;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter14;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["ask"] = new HashSet<string> { "question", "compare-baseline", "top-k-entities", "hub-cap" },
};

LabArgs parsed;
int? topK, hubCap;
try
{
    parsed = LabArgs.Parse(args, commands, flags: new HashSet<string> { "compare-baseline" });
    if (parsed.Command == "ask") parsed.Required("question");
    topK = parsed.Single("top-k-entities") is null ? null : parsed.IntOrDefault("top-k-entities", 10);
    hubCap = parsed.Single("hub-cap") is null ? null : parsed.IntOrDefault("hub-cap", 10);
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
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddAtlasEmbeddings(builder.Configuration);
builder.Services.AddAtlasLocalSearch(builder.Configuration, LabPaths.PromptsDirectory,
    Path.Combine(LabPaths.Corpus(null), "aliases.json"));
builder.Services.PostConfigure<AtlasOptions>(o =>
{
    if (topK is { } k) o.Search.Local.TopKEntities = k;                     // top_k_entities
    if (hubCap is { } cap) o.Search.Local.MaxRelationshipsPerEntity = cap;  // the per-entity hub cap
});

IHost host;
try
{
    host = builder.Build();
    host.Services.GetService<IStartupValidator>()?.Validate();             // ValidateOnStart: a bad split stops here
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
        return await LocalLab.AskAsync(host.Services, parsed.Required("question"), parsed.Flag("compare-baseline"), cts.Token);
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
    Chapter 14 lab: local search

    Reads the index Chapter 13 built (entities, relationships, text units, vectors, communities and reports) on the
    backend in Atlas:Storage:Provider. Needs Ollama with atlas-qwen3-16k and nomic-embed-text (digests set). Runs as
    an operator holding eng-all and fin-eng-restricted.

    Commands:
      ask --question q1|q3|q4|"free text" [--compare-baseline] [--top-k-entities N] [--hub-cap N]
          Find seed entities (vector search plus alias candidates), expand two capped hops with the owners and leads
          of every reached service pinned, fill the budget computed from the 16,384-token loaded context, answer with
          local-answer@v1 and resolve every cited handle to a document, section and page. Prints the seeds and how
          each arrived, the token count for each pool, for q1 the surviving dependency edges, owner rows and the
          similarity-pool ranks of BillingService and CarrierPortal, the answer, the citations, and the estimated
          prompt tokens beside InputTokenCount. --compare-baseline prints Chapter 2's k=20 log entry for the same
          question. --top-k-entities sets Atlas:Search:Local:TopKEntities and --hub-cap
          Atlas:Search:Local:MaxRelationshipsPerEntity for this run. Writes captures/ask-<id>-k<k>-cap<cap>.json.
    """);
