// Contoso.Atlas.Api: the query host. The endpoints arrive with later chapters:
// POST /api/ask/{mode} and POST /api/ask (Chapters 14-19), POST /api/index/runs and GET /api/index/runs/{runId} (Chapter 13).
var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var app = builder.Build();
app.MapDefaultEndpoints();
app.MapGet("/", () => "Contoso Atlas API");
app.Run();
