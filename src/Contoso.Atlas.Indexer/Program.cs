// Contoso.Atlas.Indexer: the index run host (Chapter 13). IndexWorker runs one index run at a time from an in-process
// request channel, and the index API starts, reads and cancels runs:
//   POST /api/index/runs                 {"corpus": "corpus/atlas-corpus-v1.0"} or {"resumeRunId": "atlas-index-r1"}
//   GET  /api/index/runs/{runId}
//   POST /api/index/runs/{runId}/cancel
// Run it from the repository root (dotnet run --project src/Contoso.Atlas.Indexer), so the relative paths in
// Atlas:Indexing (index/cache/, index/outputs/, index/runs/, corpus) and the prompts folder resolve there.
// Chapter 19 moves the endpoints into Contoso.Atlas.Api.
using Contoso.Atlas.Indexer.Pipeline;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAtlasIndexing(builder.Configuration, builder.Configuration["Atlas:Indexing:PromptsPath"] ?? "prompts");

var app = builder.Build();
app.MapIndexRuns();
app.MapGet("/", () => "Contoso Atlas indexer: POST /api/index/runs to start a run.");
app.Run();
