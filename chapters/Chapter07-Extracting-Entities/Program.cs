// Chapter 7 lab: extraction with validation, gleaning, claims and injection flags, scored on a labelled sample.
//   dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --sample 40 --gleanings 0
//   dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --sample 40 --gleanings 1
//   dotnet run --project chapters/Chapter07-Extracting-Entities -- score --labels tests/Contoso.Atlas.Tests/Labels
//   dotnet run --project chapters/Chapter07-Extracting-Entities -- flags --corpus corpus/atlas-corpus-v1.0
//   dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --corpus corpus/atlas-corpus-v1.0 --gleanings 1
using System.Reflection;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter07;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["extract"] = new HashSet<string> { "sample", "gleanings", "corpus" },
    ["score"] = new HashSet<string> { "labels" },
    ["flags"] = new HashSet<string> { "corpus" },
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
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);
builder.Services.AddOptions<AtlasOptions>().Bind(builder.Configuration.GetSection(AtlasOptions.SectionName));
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.AddAtlasExtraction(builder.Configuration, LabPaths.PromptsDirectory);
int gleanings = 0;
try
{
    gleanings = parsed.CountOrDefault("gleanings", builder.Configuration.GetValue("Atlas:Extraction:Gleanings", 1));
}
catch (LabUsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
builder.Services.PostConfigure<ExtractionOptions>(o => o.Gleanings = gleanings);   // --gleanings overrides Atlas:Extraction:Gleanings

using var host = builder.Build();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var services = host.Services;
    return parsed.Command switch
    {
        "extract" => await ExtractionLab.ExtractAsync(services, LabPaths.Corpus(parsed.Single("corpus")),
            parsed.Single("sample") is null ? null : parsed.IntOrDefault("sample", 40), gleanings, cts.Token),
        "score" => await ExtractionLab.ScoreAsync(LabPaths.Resolve(parsed.Single("labels") ?? "tests/Contoso.Atlas.Tests/Labels"), cts.Token),
        _ => await ExtractionLab.FlagsAsync(LabPaths.Corpus(parsed.Single("corpus")), services.GetRequiredService<StructureAwareChunker>(), cts.Token),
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

static void PrintHelp() => Console.WriteLine("""
    Chapter 7 lab: extracting entities and relationships

    Commands:
      extract --sample N [--gleanings 0|1]
          Chunk the corpus (Chapters 5-6), draw N units with seed 42 across the six document types (WIKI-0457
          excluded), extract them with extraction@v1 on the "extraction" client, and also extract every unit of
          WIKI-0457, reported separately. Writes captures/extract-sample<N>-g<gleanings>.jsonl (one record per unit:
          result, first pass, claims, flags, raw replies, calls, tokens) and prints the Table 7.3 columns.
      extract --corpus <folder> [--gleanings 1]
          The full run Chapter 8 starts from: every unit, written to captures/extraction-full.jsonl, with quarantined
          units also in captures/quarantine-full.jsonl.
      score [--labels <folder>]
          Score every extract-sample capture against <folder>/extraction-sample.json: entity and relationship
          precision and recall, direction errors and the invalid-output rate; a gleaning-1 run is also scored on its
          first pass. --labels defaults to tests/Contoso.Atlas.Tests/Labels.
      flags [--corpus <folder>]
          Chunk the corpus and run only the unit-level instruction-like regex (no model calls): flagged units outside
          WIKI-0457 divided by all units, with the phrases that matched.

    --gleanings overrides Atlas:Extraction:Gleanings (default 1). extract needs Ollama with atlas-qwen3-8k and
    Atlas__Llm__extraction__Digest set; score and flags need nothing but .NET.
    --corpus defaults to corpus/atlas-corpus-v1.0 (relative to the repository root).
    """);
