// Contoso.Atlas.Api: the query host.
//   POST /api/ask                    routed (Chapter 17), streamed as server-sent events (Chapter 19)
//   POST /api/ask/{mode}             vector, local, global or drift, bypassing the router
//   POST /api/index/runs             queue an index run (moved here from the Indexer in Chapter 19)
//   GET  /api/index/runs/{runId}     a run record
//   POST /api/index/runs/{runId}/cancel
// Storage credentials come from user-secrets on this project (Appendix A.4) or the environment, never from
// appsettings.json. In Development the X-Atlas-User header names a test user (samir, priya, tomas, leah).
using System.Text.Json.Serialization;
using Contoso.Atlas.Api;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Indexer.Pipeline;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var paths = RepositoryPaths.From(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddSingleton(paths);
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddAtlasEmbeddings(builder.Configuration);
builder.Services.AddAtlasAsk(builder.Configuration, paths.Prompts,
    paths.Resolve(builder.Configuration["Atlas:Search:AliasFile"] ?? "corpus/atlas-corpus-v1.0/aliases.json"),
    paths.Resolve(builder.Configuration["Atlas:Baseline:CorpusPath"] ?? "corpus/atlas-corpus-v1.0"));

// Chapter 19: the run store the Indexer polls (index runs, the query lease), the answer cache and the stream.
builder.Services.AddAtlasIndexRunStore(builder.Configuration, paths.Prompts);
paths.ResolveIndexingPaths(builder.Services);
builder.Services.AddSingleton<AnswerCache>();
builder.Services.AddSingleton<PublishStep>();                                           // Chapter 20
builder.Services.AddSingleton<IServingRun, PublishedServingRun>();
// Chapter 20: the API reads the published run's own store (its PostgreSQL database or Neo4j container).
var publishedFile = Path.Combine(paths.Resolve(builder.Configuration["Atlas:Indexing:RunsPath"] ?? "index/runs/"), "published.json");
if (File.Exists(publishedFile)
    && System.Text.Json.JsonSerializer.Deserialize<PublishedRun>(File.ReadAllText(publishedFile), FileStageOutputStore.Json) is { } published)
    builder.Services.PostConfigure<StorageOptions>(o => RunStoreTargets.Apply(o, builder.Configuration, published.RunId));
builder.Services.AddScoped<AskStream>();
builder.Services.AddAskAdmission();

var app = builder.Build();
app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapGet("/", () => "Contoso Atlas API: POST /api/ask or /api/ask/{mode} (server-sent events).");
app.MapAskEndpoints();
app.MapGroup("").RequireAuthorization(AskEndpoints.OperatorPolicy).MapIndexRuns();   // operators queue index runs
app.Run();
