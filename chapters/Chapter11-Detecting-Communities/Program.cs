// Chapter 11 lab: hierarchical Leiden on either backend, a membership diff between runs, and community inspection.
//   dotnet run --project chapters/Chapter11-Detecting-Communities -- cluster --seed 42 --out captures/run-a.json
//   dotnet run --project chapters/Chapter11-Detecting-Communities -- diff captures/run-a.json captures/run-b.json
//   dotnet run --project chapters/Chapter11-Detecting-Communities -- inspect --level 0 --top 5
using System.Reflection;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter11;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["cluster"] = new HashSet<string> { "seed", "out" },
    ["diff"] = new HashSet<string>(),
    ["inspect"] = new HashSet<string> { "level", "top" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, positional: new HashSet<string> { "diff" });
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
if (parsed.Command == "diff")
{
    try
    {
        return await ClusterLab.DiffAsync(parsed.Positionals, cts.Token);   // reads two run files; no store needed
    }
    catch (LabUsageException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
}

var builder = Host.CreateApplicationBuilder([]);
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);   // the Indexer's secrets id
builder.Services.AddOptions<AtlasOptions>().Bind(builder.Configuration.GetSection(AtlasOptions.SectionName));
builder.Services.AddAtlasGraphStore(builder.Configuration);   // the store, and the GDS or in-process detector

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
            "cluster" => await ClusterLab.ClusterAsync(host.Services,
                parsed.CountOrDefault("seed", 42), parsed.Required("out"), cts.Token),
            _ => await ClusterLab.InspectAsync(host.Services, parsed.CountOrDefault("level", 0), parsed.IntOrDefault("top", 5), cts.Token),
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
    Chapter 11 lab: detecting communities with Leiden

    The backend is Atlas:Storage:Provider: Neo4j runs Leiden in Graph Data Science, PostgreSql runs the in-process C#
    implementation. Settings come from Atlas:Clustering (Resolution 1.0, Seed 42, MaxClusterSize 10, Theta 0.01,
    ExcludedEntityIds, DownWeightedEntityIds, DownWeightFactor 0.25). Needs Chapter 9's load; no model calls.

    Commands:
      cluster --seed N --out <file>
          Drop leftover atlas-entities-* projections (Neo4j), record gds.version() or the .NET version, build the
          hierarchy (re-partitioning every community over MaxClusterSize, logging any that won't split), replace the
          stored communities, and print the setup line, the level count and the community sizes per level. Writes the
          run to <file>; a path starting captures/ goes to this lab's captures folder.
      diff <run-a.json> <run-b.json>
          Weighted best-match Jaccard between two runs, level by level, in both directions. Needs no store.
      inspect --level L --top N
          The stored communities at level L, each with its size and its top N members by Chapter 8's degree
          (distinct neighbours, ties by id).
    """);
