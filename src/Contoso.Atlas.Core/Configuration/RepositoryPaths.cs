using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Core.Configuration;

/// <summary>
/// Chapter 19: the hosts resolve the repository's folders (prompts/, corpus/, index/) against Atlas:Paths:Repository
/// when set, otherwise against the folder above the content root that holds GraphRagInAction.sln. Under Aspire each
/// project runs in its own folder, so a relative "index/runs/" would otherwise mean a different place per host, and
/// the API and the Indexer must share one run store.
/// </summary>
public sealed class RepositoryPaths(string root)
{
    public string Root => root;

    public string Prompts => Path.Combine(root, "prompts");

    public string Resolve(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(root, path));

    public static RepositoryPaths From(IConfiguration config, string contentRoot)
    {
        if (config["Atlas:Paths:Repository"] is { Length: > 0 } configured) return new RepositoryPaths(Path.GetFullPath(configured));
        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "GraphRagInAction.sln"))) return new RepositoryPaths(dir.FullName);
        throw new InvalidOperationException(
            "Can't find GraphRagInAction.sln above the content root. Set Atlas:Paths:Repository to the repository folder.");
    }

    /// <summary>Atlas:Indexing's relative paths (cache, outputs, runs, corpus root) against the repository root.</summary>
    public IServiceCollection ResolveIndexingPaths(IServiceCollection services) =>
        services.PostConfigure<IndexingOptions>(o =>
        {
            o.CachePath = Resolve(o.CachePath);
            o.OutputsPath = Resolve(o.OutputsPath);
            o.RunsPath = Resolve(o.RunsPath);
            o.CorpusRoot = Resolve(o.CorpusRoot);
        });
}
