namespace Contoso.Atlas.Labs;

/// <summary>
/// Locates the repository root (the folder holding GraphRagInAction.sln), the running lab's folder,
/// its captures/ folder, the prompts/ folder and the corpus. Relative paths typed on the command line
/// are resolved against the repository root, because the chapters print them that way.
/// </summary>
public static class LabPaths
{
    public const string DefaultCorpus = "corpus/atlas-corpus-v1.0";

    public static string RepositoryRoot { get; } = FindUp(dir => File.Exists(Path.Combine(dir, "GraphRagInAction.sln")))
        ?? throw new InvalidOperationException("Can't find GraphRagInAction.sln above the lab. Run the lab from inside the repository.");

    public static string LabDirectory { get; } = FindUp(dir => Directory.EnumerateFiles(dir, "Contoso.Atlas.Labs.Chapter*.csproj").Any())
        ?? Directory.GetCurrentDirectory();

    public static string CapturesDirectory => Directory.CreateDirectory(Path.Combine(LabDirectory, "captures")).FullName;

    public static string PromptsDirectory => Path.Combine(RepositoryRoot, "prompts");

    public static string ChapterCaptures(string chapterFolder) => Path.Combine(RepositoryRoot, "chapters", chapterFolder, "captures");

    public static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(RepositoryRoot, path));

    /// <summary>
    /// A path a chapter prints as <c>captures/…</c> belongs to the running lab's captures folder; any other relative
    /// path is resolved against the repository root, as <see cref="Resolve"/> does.
    /// </summary>
    public static string ResolveCapture(string path) =>
        !Path.IsPathRooted(path) && (path.StartsWith("captures/", StringComparison.Ordinal) || path.StartsWith("captures\\", StringComparison.Ordinal))
            ? Path.GetFullPath(Path.Combine(LabDirectory, path))
            : Resolve(path);

    public static string Corpus(string? path)
    {
        var full = Resolve(path ?? DefaultCorpus);
        if (!Directory.Exists(full))
            throw new LabUsageException($"Corpus folder '{full}' doesn't exist.");
        return full;
    }

    public static string Prompt(string fileName)
    {
        var path = Path.Combine(PromptsDirectory, fileName);
        return File.Exists(path) ? path : throw new FileNotFoundException($"Prompt file '{path}' is missing.", path);
    }

    private static string? FindUp(Func<string, bool> predicate)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (predicate(dir.FullName)) return dir.FullName;
            }
        }
        return null;
    }
}
