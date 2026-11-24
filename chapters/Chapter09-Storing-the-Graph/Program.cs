// Chapter 9 lab: load the resolved graph into Neo4j or PostgreSQL twice, run Q1 as a two-hop query, show the MERGE trap.
//   dotnet run --project chapters/Chapter09-Storing-the-Graph -- load --twice
//   dotnet run --project chapters/Chapter09-Storing-the-Graph -- q1 --vendor vendor:fabrikam-payments
//   dotnet run --project chapters/Chapter09-Storing-the-Graph -- trap --no-constraints
using System.Reflection;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter09;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["load"] = new HashSet<string> { "twice" },
    ["q1"] = new HashSet<string> { "vendor" },
    ["trap"] = new HashSet<string> { "no-constraints" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, flags: new HashSet<string> { "twice", "no-constraints" });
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
builder.Services.AddAtlasChunking();
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddSingleton<IGraphCounts>(sp =>
    sp.GetRequiredService<IOptions<StorageOptions>>().Value.Provider == "Neo4j"
        ? new GraphCounts(sp.GetRequiredService<IDriver>(), sp.GetRequiredService<IOptions<StorageOptions>>())
        : new PostgresGraphCounts(sp.GetRequiredService<NpgsqlDataSource>()));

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
            "load" => await LoadLab.LoadAsync(host.Services, parsed.Flag("twice"), cts.Token),
            "q1" => await Q1Lab.RunAsync(host.Services, parsed.Single("vendor") ?? Q1Lab.DefaultVendor, cts.Token),
            _ => await TrapLab.RunAsync(host.Services, parsed.Flag("no-constraints"), cts.Token),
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
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 9 lab: storing the graph in Neo4j or PostgreSQL

    The backend is Atlas:Storage:Provider (appsettings.json: Neo4j). Override it with the environment variable
    Atlas__Storage__Provider=PostgreSql or =Neo4j. Credentials come from user-secrets on src/Contoso.Atlas.Indexer
    (Atlas:Storage:Neo4j:User and :Password, Atlas:Storage:PostgreSql:ConnectionString), never from files.
    Input: Chapter 8's chapters/Chapter08-Entity-Resolution/captures/graph.json and the corpus in corpus/atlas-corpus-v1.0.

    Commands:
      load [--twice]
          EnsureSchemaAsync, then load documents, text units, entities, mentions and relationships in batches of
          Atlas:Storage:BatchSize. Prints the elapsed time per stage, the node and relationship counts (Neo4j) or the
          row counts of the five tables (PostgreSQL), and the relationship weight sum rounded to six decimals.
          --twice loads everything again and checks that every count and the weight sum are identical.
          Writes captures/load-<provider>.json.
      q1 [--vendor <entity id>]
          Run Queries/q1.cypher (Neo4j) or Queries/q1.sql (PostgreSQL): services within two hops of the vendor
          (default vendor:fabrikam-payments), with today's owner team, tech lead and source documents. Writes
          captures/q1-<provider>.json and, when the other provider's file exists for the same vendor, diffs the two
          result sets row for row with source lists compared as sets.
      trap [--no-constraints]
          Neo4j only. Empty the graph, then drop the uniqueness constraints (--no-constraints) or restore them (plain
          trap), load the entities and MERGE the extracted relationships with Example 9.2's whole-pattern MERGE from
          two concurrent writers. Prints each writer's error and the number of service:payments-gateway nodes.
          Afterwards run plain `trap` (after --no-constraints) and then `load` to restore the graph.
    """);
