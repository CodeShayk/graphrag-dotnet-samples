// Chapter 2 lab: the vector-RAG baseline.
//   dotnet run --project chapters/Chapter02-Vector-RAG-Baseline -- baseline --k 5 --k 20
//   dotnet run --project chapters/Chapter02-Vector-RAG-Baseline -- summarize
using CommunityToolkit.VectorData.InMemory;
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter02;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;
using Microsoft.ML.Tokenizers;
using OllamaSharp;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<AtlasOptions>()
    .Bind(builder.Configuration.GetSection(AtlasOptions.SectionName))
    .Validate(o => o.Chunking.Overlap < o.Chunking.Size, "Atlas:Chunking:Overlap must be smaller than Size.");

// One client per model. Chapter 4 replaces these with keyed, middleware-wrapped registrations.
builder.Services.AddSingleton<IChatClient>(sp =>
{
    var atlas = sp.GetRequiredService<IOptions<AtlasOptions>>().Value;
    return new OllamaApiClient(atlas.Ollama.Endpoint, atlas.Models.Chat);
});
builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
{
    var atlas = sp.GetRequiredService<IOptions<AtlasOptions>>().Value;
    return new OllamaApiClient(atlas.Ollama.Endpoint, atlas.Models.Embedding);
});
builder.Services.AddSingleton<Tokenizer>(_ => TiktokenTokenizer.CreateForModel("gpt-4o"));

// Baseline services: an in-memory vector store, the naive chunker, the indexer and the answerer.
builder.Services.AddSingleton<VectorStore>(_ => new InMemoryVectorStore());
builder.Services.AddSingleton<NaiveChunker>();
builder.Services.AddSingleton<BaselineIndexer>();
builder.Services.AddSingleton(sp => new BaselineRag(
    sp.GetRequiredService<VectorStore>(),
    sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
    sp.GetRequiredService<IChatClient>(),
    sp.GetRequiredService<Tokenizer>(),
    File.ReadAllText(LabPaths.Prompt("baseline-answer@v1.txt"))));

using var host = builder.Build();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

return await BaselineLab.RunAsync(host.Services, args, cts.Token);
