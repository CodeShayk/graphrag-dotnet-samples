// Chapter 13 lab: the index run host with the index API, the stop-and-resume lab and the v1.1 incremental lab.
//   dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- index --corpus corpus/atlas-corpus-v1.0
//   dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- index --resume atlas-index-r1
//   dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- index --replay atlas-index-r1
//   dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- update --corpus corpus/atlas-corpus-v1.1 --previous atlas-index-r1
//   dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- changes --run atlas-index-r2 --document DOC-WIKI-0311
using System.Reflection;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter13;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["index"] = new HashSet<string> { "corpus", "resume", "replay" },
    ["update"] = new HashSet<string> { "corpus", "previous" },
    ["changes"] = new HashSet<string> { "run", "document" },
};

LabArgs parsed;
StartIndexRun? start = null;
try
{
    parsed = LabArgs.Parse(args, commands);
    start = parsed.Command switch
    {
        "index" => (parsed.Single("corpus"), parsed.Single("resume"), parsed.Single("replay")) switch
        {
            ({ } corpus, null, null) => new StartIndexRun(Corpus: LabPaths.Corpus(corpus)),
            (null, { } resume, null) => new StartIndexRun(ResumeRunId: resume),
            (null, null, { } replay) => new StartIndexRun(ResumeRunId: replay, Replay: true),
            _ => throw new LabUsageException("index takes exactly one of --corpus <folder>, --resume <run> or --replay <run>."),
        },
        "update" => new StartIndexRun(Corpus: LabPaths.Corpus(parsed.Required("corpus")), PreviousRunId: parsed.Required("previous")),
        _ => null,
    };
    if (parsed.Command == "changes") { parsed.Required("run"); parsed.Required("document"); }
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

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = LabPaths.LabDirectory });
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);   // the Indexer's secrets id
builder.Services.AddAtlasIndexing(builder.Configuration, LabPaths.PromptsDirectory);
builder.Services.ResolveIndexingPathsAgainstRepository();
builder.WebHost.UseUrls(builder.Configuration["Chapter13:Url"] ?? "http://localhost:5313");

WebApplication app;
try
{
    app = builder.Build();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
app.MapIndexRuns();

var storage = app.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
try
{
    if (parsed.Command == "changes")
        return await IndexLab.ChangesAsync(app.Services, parsed.Required("run"), parsed.Required("document"), CancellationToken.None);
    return await IndexLab.RunAsync(app, start!, CancellationToken.None);
}
catch (LabUsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (OptionsValidationException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine("Set Atlas__Llm__extraction__Digest, Atlas__Llm__answering__Digest and Atlas__Llm__judge__Digest " +
                            "(the qwen3:8b blob from `ollama show --modelfile atlas-qwen3-8k`, Chapter 3), Atlas__Embedding__Digest " +
                            "(Chapter 10), and the storage secrets from Chapter 9.");
    return 2;
}
catch (Exception ex) when (LabStorage.Explain(ex, storage) is { } message)
{
    Console.Error.WriteLine(message);
    return 2;
}
finally
{
    await app.DisposeAsync();
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 13 lab: orchestrating indexing

    Hosts IndexWorker and the index API (POST /api/index/runs, GET /api/index/runs/{runId},
    POST /api/index/runs/{runId}/cancel) on Chapter13:Url (http://localhost:5313) while a run executes, so you can
    read the run record from another terminal. Needs Ollama with atlas-qwen3-8k and nomic-embed-text (every
    Atlas__Llm__<key>__Digest and Atlas__Embedding__Digest set) and the graph store from Chapter 9. Run records,
    stage outputs and the response cache go to index/runs/, index/outputs/ and index/cache/ at the repository root.

    Commands:
      index --corpus <folder>
          Start a new run (atlas-index-r1, r2, ...) over a corpus folder: parse, chunk, extract, resolve, load, cluster,
          report and embed. Stop it with Ctrl+C: the run record ends Interrupted and can be resumed.
      index --resume <run>
          Resume an interrupted, cancelled or failed run. Refused (and the refusal names the field) when a model digest,
          prompt version, chunker version or output-shaping setting differs from the run record.
      index --replay <run>
          Rerun a completed run ignoring its stage outputs, so every call goes through the response cache.
      update --corpus <folder> --previous <run>
          Apply a corpus change to a completed run as a new run: diff the manifest, remove what deleted and changed
          documents contributed, extract only new text, resolve, load what changed, prune orphans, re-cluster, reuse
          reports by membership and re-embed what changed.
      changes --run <run> --document <DOC-id>
          Print what an update changed (diff, entities, communities with their Jaccard, reports reused, regenerated and
          retired) and check that nothing in the store, the stage outputs or the cache still refers to the document.

    Every run prints the skipped, cache-hit and cache-miss counts per stage, and the two checks from Section 13.3.
    """);
