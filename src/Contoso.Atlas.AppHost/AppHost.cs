// Minimal Aspire AppHost. Chapter 19 adds Ollama, the graph-store container and the indexer.
var builder = DistributedApplication.CreateBuilder(args);

builder.AddProject<Projects.Contoso_Atlas_Api>("api");

builder.Build().Run();
