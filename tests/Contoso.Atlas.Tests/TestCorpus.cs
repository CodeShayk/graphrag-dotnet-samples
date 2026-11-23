namespace Contoso.Atlas.Tests;

/// <summary>
/// Locates the sample corpus copied next to the test assembly (see the test project's None items).
/// Later chapters add parsing helpers here (Chapter 5's <c>TestCorpus.ParseAsync</c>); the class is partial for that.
/// </summary>
public static partial class TestCorpus
{
    public const string Version = "atlas-corpus-v1.0";

    public static string Root => Path.Combine(AppContext.BaseDirectory, "corpus", Version);

    public static string AclManifestPath => Path.Combine(Root, "acl.json");

    /// <summary>Every document file in the corpus (the acl.json and aliases.json manifests excluded).</summary>
    public static IReadOnlyList<string> Files =>
        [.. Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) is not ("acl.json" or "aliases.json"))
            .Order(StringComparer.Ordinal)];

    /// <summary>The path of the document whose corpus id (file name without extension) is <paramref name="corpusId"/>.</summary>
    public static string PathOf(string corpusId) =>
        Files.Single(f => string.Equals(Path.GetFileNameWithoutExtension(f), corpusId, StringComparison.Ordinal));
}
