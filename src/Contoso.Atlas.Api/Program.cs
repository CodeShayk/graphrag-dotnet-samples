// Contoso.Atlas.Api: the query host.
//   POST /api/ask           routed (Chapter 17): rules, then the router@v1 classifier
//   POST /api/ask/{mode}    vector, local, global or drift, bypassing the router
// Storage credentials come from user-secrets on this project (dotnet user-secrets ... --project src/Contoso.Atlas.Api)
// or the environment, never from appsettings.json.
using System.Text.Json.Serialization;
using Contoso.Atlas.Api;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var paths = AtlasPaths.From(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddSingleton(paths);
builder.Services.AddAtlasLlm(builder.Configuration);
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddAtlasEmbeddings(builder.Configuration);
builder.Services.AddAtlasAsk(builder.Configuration, paths.Prompts,
    paths.Resolve(builder.Configuration["Atlas:Search:AliasFile"] ?? "corpus/atlas-corpus-v1.0/aliases.json"),
    paths.Resolve(builder.Configuration["Atlas:Baseline:CorpusPath"] ?? "corpus/atlas-corpus-v1.0"));

var app = builder.Build();
app.MapDefaultEndpoints();
app.MapGet("/", () => "Contoso Atlas API: POST /api/ask or /api/ask/{mode}.");
app.MapAskEndpoints();
app.Run();
