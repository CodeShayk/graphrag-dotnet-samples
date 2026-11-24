// Chapter 8 lab: entity resolution tier by tier, the merge log, and the resolved graph.
//   dotnet run --project chapters/Chapter08-Entity-Resolution -- resolve --report
//   dotnet run --project chapters/Chapter08-Entity-Resolution -- merge-log --entity service:route-optimizer
//   dotnet run --project chapters/Chapter08-Entity-Resolution -- show --entity service:return-order-service
using System.Reflection;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter08;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["resolve"] = new HashSet<string> { "report" },
    ["merge-log"] = new HashSet<string> { "entity" },
    ["show"] = new HashSet<string> { "entity" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, flags: new HashSet<string> { "report" });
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
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);
builder.Services.AddOptions<AtlasOptions>().Bind(builder.Configuration.GetSection(AtlasOptions.SectionName));
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.AddAtlasResolution(builder.Configuration, LabPaths.PromptsDirectory);

using var host = builder.Build();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    return parsed.Command switch
    {
        "resolve" => await ResolutionLab.ResolveAsync(host.Services, parsed.Flag("report"), cts.Token),
        "merge-log" => await ResolutionLab.MergeLogAsync(parsed.Required("entity"), cts.Token),
        _ => await ResolutionLab.ShowAsync(parsed.Required("entity"), cts.Token),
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
    Console.Error.WriteLine("Set Atlas__Llm__extraction__Digest to the first 12 hex characters of the FROM blob in " +
                            "`ollama show --modelfile atlas-qwen3-8k` (Chapter 3).");
    return 2;
}
catch (SummarizationTruncatedException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 8 lab: entity resolution and graph construction

    Commands:
      resolve [--report]
          Read Chapter 7's full-run extraction (chapters/Chapter07-Extracting-Entities/captures/extraction-full.jsonl),
          resolve mentions through the four tiers (normalized names, the curated alias file
          corpus/atlas-corpus-v1.0/aliases.json, embedding similarity within type blocks, LLM adjudication), and build
          the resolved graph (summarized descriptions, weights, dated relationships). Prints the node count after each
          tier and writes captures/merge-log.jsonl, review.jsonl, pairs.jsonl and graph.json. --report also prints the
          calibration, service:ros before tier 2, possible homonyms, the review file, Q3's incidents and Q4's as-of
          lookups, and writes captures/resolution-report.json. Thresholds are calibrated on
          tests/Contoso.Atlas.Tests/Labels/resolution-pairs.json when enough labelled ids occur in the run.
          Needs Ollama with atlas-qwen3-8k and nomic-embed-text, and Atlas__Llm__extraction__Digest set.
      merge-log --entity <id>
          Print every merge-log entry for an entity and whatever merged into it: tier, cosine or verdict, reason,
          evidence documents and moved mentions.
      show --entity <id>
          Print a resolved entity: name, spellings, description, degree, aclGroups, provenance and relationships, and
          whether any merge-log entry links it to service:route-optimizer.
    """);
