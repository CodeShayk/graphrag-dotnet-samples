// Contoso.Atlas.Indexer: the index run worker (Chapter 13; Chapter 19 moved the index-run endpoints into
// Contoso.Atlas.Api). IndexWorker polls the run store for Queued runs that the API writes, runs one at a time, and
// waits on the GPU schedule (Atlas:Serving: the batch window, query leases, the quiet period) before each model call.
// Relative paths in Atlas:Indexing and the prompts folder resolve against the repository root, wherever it runs from.
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Indexer.Pipeline;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
var paths = RepositoryPaths.From(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddAtlasIndexing(builder.Configuration, paths.Resolve(builder.Configuration["Atlas:Indexing:PromptsPath"] ?? "prompts"));
builder.Services.AddAtlasGpuSchedule(builder.Configuration);
paths.ResolveIndexingPaths(builder.Services);

var app = builder.Build();
app.MapDefaultEndpoints();
app.MapGet("/", () => "Contoso Atlas indexer: queue runs with POST /api/index/runs on the API.");
app.Run();
