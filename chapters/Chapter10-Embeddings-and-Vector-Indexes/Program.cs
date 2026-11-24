// Chapter 10 lab: embed entities and text units beside the graph, measure the vector index's recall, ablate prefixes.
//   dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- embed --target entities
//   dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- recall --queries 30 --k 10
//   dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- prefixes --query pay-gw --query ROS --query route-opt
using System.Reflection;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter10;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["embed"] = new HashSet<string> { "target" },
    ["recall"] = new HashSet<string> { "queries", "k" },
    ["prefixes"] = new HashSet<string> { "query" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands);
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
builder.Services.AddOptions<AtlasOptions>().Bind(builder.Configuration.GetSection(AtlasOptions.SectionName));
builder.Services.AddAtlasEmbeddings(builder.Configuration);
builder.Services.AddAtlasGraphStore(builder.Configuration);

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
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    var storage = host.Services.GetRequiredService<IOptions<StorageOptions>>();
    try
    {
        return parsed.Command switch
        {
            "embed" => await EmbeddingLab.EmbedAsync(host.Services, parsed.Single("target"), cts.Token),
            "recall" => await EmbeddingLab.RecallAsync(host.Services, parsed.IntOrDefault("queries", 30), parsed.IntOrDefault("k", 10), cts.Token),
            _ => await EmbeddingLab.PrefixesAsync(host.Services, parsed.All("query"), cts.Token),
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
        return 2;
    }
    catch (Exception ex) when (LabStorage.Explain(ex, storage.Value) is { } message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("re-embed", StringComparison.Ordinal))
    {
        Console.Error.WriteLine(ex.Message);   // EmbeddingSpaceGuard refused a mixed index
        return 1;
    }
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 10 lab: embeddings and vector indexes

    The backend is Atlas:Storage:Provider (Neo4j by default; Atlas__Storage__Provider=PostgreSql to switch), with the
    credentials from Chapter 9's user-secrets on src/Contoso.Atlas.Indexer. embed, recall and prefixes need Ollama
    with nomic-embed-text; set Atlas__Embedding__Digest to the first 12 hex characters of its digest (`ollama list`).

    Commands:
      embed [--target entities|text-units]
          Check that Ollama serves nomic-embed-text with the digest in Atlas:Embedding:Digest, create the vector
          indexes (Neo4j: entity_embedding, text_unit_embedding; PostgreSQL: Embeddings/PostgreSql/vectors.sql),
          build every input with its search_document: prefix under the Atlas:Embedding:MaxInputTokens cap (entities
          with their Chapter 8 aliases), skip rows whose stored input hash and space already match, embed the rest in
          batches of 32 and write vector, embedding space and input hash. Without --target it embeds both targets.
          Prints r_nomic (prompt_eval_count / tiktoken) on a sample. Needs Chapter 9's load.
      recall [--queries N] [--k K]
          Run the guard, then the first N (default and maximum 30) queries in recall-queries.txt through the entity
          index (Neo4j: 3 x k candidates; pgvector: hnsw.ef_search 100) and through an exact cosine pass in C# over the
          stored vectors. Prints recall@k per query, the mean, the lowest and how many fell below 1.0.
      prefixes [--query <text>]...
          In memory, no store: embed every entity input with and without the prefixes, and print the rank of each
          entity that carries the query as a name under both conventions (default queries pay-gw, ROS, route-opt).
    """);
