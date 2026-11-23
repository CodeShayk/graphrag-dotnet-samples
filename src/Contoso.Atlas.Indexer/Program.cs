// Contoso.Atlas.Indexer: the indexing host. Its stages (parse, chunk, extract, resolve, load, cluster,
// report, embed) arrive chapter by chapter; Chapter 13 turns them into a resumable pipeline.
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
using var host = builder.Build();
Console.WriteLine("Contoso Atlas indexer: no stages are registered yet (Chapter 13 adds the pipeline).");
