// Chapter 3 lab: running models locally with Ollama.
//   dotnet run --project chapters/Chapter03-Running-Models-Locally -- throughput --slots 1 --model atlas-qwen3-8k --num-ctx 8192
//   dotnet run --project chapters/Chapter03-Running-Models-Locally -- canary --model qwen3:8b --num-ctx 4096
//   dotnet run --project chapters/Chapter03-Running-Models-Locally -- probe
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter03;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.ML.Tokenizers;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddOptions<AtlasOptions>()
    .Bind(builder.Configuration.GetSection(AtlasOptions.SectionName))
    .Validate(o => o.Chunking.Overlap < o.Chunking.Size, "Atlas:Chunking:Overlap must be smaller than Size.");
builder.Services.AddOptions<TruncationProbeOptions>()
    .Bind(builder.Configuration.GetSection("Atlas:TruncationProbe"));
builder.Services.AddSingleton<Tokenizer>(_ => TiktokenTokenizer.CreateForModel("gpt-4o"));
builder.Services.AddSingleton<NaiveChunker>();
builder.Services.AddSingleton<TruncationProbe>();

using var host = builder.Build();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

return await RuntimeLab.RunAsync(host.Services, args, cts.Token);
