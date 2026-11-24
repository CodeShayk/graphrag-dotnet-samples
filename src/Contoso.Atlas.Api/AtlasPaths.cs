namespace Contoso.Atlas.Api;

/// <summary>
/// The repository folders the API reads: prompts/, the alias table and the baseline corpus. They resolve against
/// Atlas:Paths:Repository when set, otherwise against the folder above the content root that holds
/// GraphRagInAction.sln (the API runs from the repository or from its project folder under Aspire).
/// </summary>
public sealed class AtlasPaths(string repositoryRoot)
{
    public string RepositoryRoot => repositoryRoot;

    public string Prompts => Path.Combine(repositoryRoot, "prompts");

    public string Resolve(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(repositoryRoot, path));

    public static AtlasPaths From(IConfiguration config, string contentRoot)
    {
        if (config["Atlas:Paths:Repository"] is { Length: > 0 } configured) return new AtlasPaths(Path.GetFullPath(configured));
        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "GraphRagInAction.sln"))) return new AtlasPaths(dir.FullName);
        throw new InvalidOperationException(
            "Can't find GraphRagInAction.sln above the API's content root. Set Atlas:Paths:Repository to the repository folder.");
    }
}
