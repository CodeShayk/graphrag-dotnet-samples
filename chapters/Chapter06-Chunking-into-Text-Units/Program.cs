// Chapter 6 lab: structure-aware chunking and the tokenizer-mismatch run.
//   dotnet run --project chapters/Chapter06-Chunking-into-Text-Units -- chunk --corpus corpus/atlas-corpus-v1.0 --size 600 --overlap 100
//   dotnet run --project chapters/Chapter06-Chunking-into-Text-Units -- mismatch --sample 50 --seed 42
using System.Reflection;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter06;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["chunk"] = new HashSet<string> { "corpus", "size", "overlap" },
    ["mismatch"] = new HashSet<string> { "corpus", "sample", "seed" },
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
var section = builder.Configuration.GetSection(AtlasOptions.SectionName);
builder.Services.AddOptions<AtlasOptions>().Bind(section).PostConfigure(o =>
{
    // --size and --overlap override Atlas:Chunking for this run only.
    if (parsed.Command == "chunk")
    {
        o.Chunking.Size = parsed.IntOrDefault("size", o.Chunking.Size);
        o.Chunking.Overlap = parsed.Single("overlap") is { } value && value == "0" ? 0 : parsed.IntOrDefault("overlap", o.Chunking.Overlap);
    }
});
builder.Services.AddAtlasChunking();
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.AddAtlasUncachedChatClient("extraction");     // the extraction options layer without the cache
builder.Services.AddSingleton<MismatchLab>();

using var host = builder.Build();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var services = host.Services;
    var corpus = LabPaths.Corpus(parsed.Single("corpus"));
    var chunking = services.GetRequiredService<IOptions<AtlasOptions>>().Value.Chunking;
    if (chunking.Overlap >= chunking.Size)
        throw new LabUsageException("--overlap must be smaller than --size.");
    var chunker = services.GetRequiredService<StructureAwareChunker>();

    return parsed.Command == "chunk"
        ? await ChunkLab.RunAsync(corpus, chunking.Size, chunking.Overlap, chunker, cts.Token)
        : await MismatchCommand.RunAsync(services, corpus, parsed.IntOrDefault("sample", 50), parsed.IntOrDefault("seed", 42), cts.Token);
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
    Chapter 6 lab: chunking into text units

    Commands:
      chunk [--corpus <folder>] [--size N] [--overlap N]
          Parse (Chapter 5) and chunk every distinct document with StructureAwareChunker (chunker@v1). Prints unit
          counts per document type, mean fill, units over budget, total overlap tokens and the projected extraction
          calls, then checks every runbook dependency table: it fails (exit 1) if a row was cut or a table spans more
          than one unit. Writes the units as JSON lines to captures/units-<size>-<overlap>.jsonl.
          --size and --overlap default to Atlas:Chunking (600 / 100).
      mismatch [--corpus <folder>] [--sample 50] [--seed 42]
          Draw a seeded sample of units across the six document types and compare each unit's tiktoken count with
          the prompt_eval_count atlas-qwen3-8k reports through the "extraction-uncached" client (template overhead
          subtracted). Prints min / median / max ratio per document type and writes the rows to captures/.
          Needs Ollama with atlas-qwen3-8k and Atlas__Llm__extraction__Digest set.

    --corpus defaults to corpus/atlas-corpus-v1.0 (relative to the repository root).
    """);
