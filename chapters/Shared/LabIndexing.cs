using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Labs;

/// <summary>Chapter 13 on: the labs resolve Atlas:Indexing's relative paths against the repository root, as they do for paths on the command line.</summary>
public static class LabIndexing
{
    public static IServiceCollection ResolveIndexingPathsAgainstRepository(this IServiceCollection services) =>
        services.PostConfigure<IndexingOptions>(o =>
        {
            o.CachePath = LabPaths.Resolve(o.CachePath);
            o.OutputsPath = LabPaths.Resolve(o.OutputsPath);
            o.RunsPath = LabPaths.Resolve(o.RunsPath);
            o.CorpusRoot = LabPaths.Resolve(o.CorpusRoot);
        });
}
